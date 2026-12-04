using System.Text;
using System.Text.Json.Nodes;
using AllApi.Infrastructure;
using AllApi.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Regression;

var tests = new List<(string Name, Func<Task> Run)>();
GamesTests.Register(tests);
AuthTests.Register(tests);
void Test(string name, Func<Task> run) => tests.Add((name, run));
MetadataSyncService Sync(DatabaseFake db, MetadataFake metadata) => new(db.Client, metadata, NullLogger<MetadataSyncService>.Instance);

Test("Supabase public/user/service credentials are isolated across shared client", async () =>
{
    using var http = new HttpFake { Respond = _ => Task.FromResult(HttpFake.Reply("[]")) };
    var client = new SupabaseRestClient(http, Fixtures.Config());
    await client.SendAsync(HttpMethod.Get, "/rest/v1/items");
    await client.SendAsync(HttpMethod.Get, "/rest/v1/items", token: "user-one");
    await client.SendAsync(HttpMethod.Get, "/rest/v1/items", service: true);
    await client.SendAsync(HttpMethod.Get, "/rest/v1/items", luma: true, service: true);
    await client.SendAsync(HttpMethod.Get, "/rest/v1/items", luma: true);
    await Task.WhenAll(Enumerable.Range(0, 12).Select(i => client.SendAsync(HttpMethod.Get, "/rest/v1/items", token: "user-" + i)));
    Check.Equal<string?>(null, http.Calls[0].Bearer); Check.Equal("Bearer user-one", http.Calls[1].Bearer);
    Check.Equal("sb_publishable_public", http.Calls[1].Key); Check.Equal("Bearer eyJgeneral-service", http.Calls[2].Bearer);
    Check.Equal("luma.test", http.Calls[3].Uri.Host); Check.Equal("Bearer eyJluma-service", http.Calls[3].Bearer);
    Check.Equal("sb_publishable_luma", http.Calls[4].Key); Check.Equal<string?>(null, http.Calls[4].Bearer);
    Check.Equal(12, http.Calls.Skip(5).Select(c => c.Bearer).Distinct().Count());
    Check.Equal(0, http.CreateClient("supabase").DefaultRequestHeaders.Count());
    var modern = new SupabaseRestClient(http, Fixtures.Config(("LUMASTORE_SUPABASE_SERVICE_ROLE_KEY", "sb_secret_private")));
    await modern.SendAsync(HttpMethod.Get, "/rest/v1/items", luma: true, service: true);
    Check.Equal<string?>(null, http.Calls.Last().Bearer);
});
Test("Supabase encodes filters and preserves backend status/code without leaking payload", async () =>
{
    using var http = new HttpFake { Respond = _ => Task.FromResult(HttpFake.Reply("[]")) };
    var db = new SupabaseRestClient(http, Fixtures.Config());
    const string filter = "eq.\"a&b,+ /雪\"";
    await db.SendAsync(HttpMethod.Get, "/rest/v1/items", new Dictionary<string, string?> { ["id"] = filter, ["omit"] = null });
    Check.Equal(filter, DatabaseFake.Query(http.Calls.Single().Uri)["id"]); Check.True(http.Calls[0].Uri.Query.Contains("%26"));
    foreach (var path in new[] { "https://evil.test", "//evil.test", "/../secrets", "/rest?bad", "/rest#bad" })
        await Check.Throws<ArgumentException>(() => db.SendAsync(HttpMethod.Get, path));
    http.Respond = _ => Task.FromResult(HttpFake.Reply("""{"code":"42501","message":"TOP-SECRET","details":"private"}""", 403));
    var error = await Check.Throws<ApiException>(() => db.SendAsync(HttpMethod.Get, "/rest/v1/items"));
    Check.Equal(403, error.StatusCode); Check.True(!error.ToString().Contains("TOP-SECRET"));
    Check.Equal("42501", error.Code);
    http.Respond = _ => Task.FromResult(HttpFake.Reply("TOP-SECRET", 502));
    Check.Equal(502, (await Check.Throws<ApiException>(() => db.SendAsync(HttpMethod.Get, "/rest/v1/items"))).StatusCode);
});
Test("Fastlane partial locales, ranked fallback, immutable SHA, numeric screenshots and changelog priority", async () =>
{
    var f = new GithubFake(); var result = (await f.Fetch())!;
    Check.Equal("en-US", result["locale"]!.GetValue<string>()); Check.Equal(GithubFake.Sha, result["commitSha"]!.GetValue<string>());
    var locales = result["localized_metadata"]!.AsArray(); Check.Equal("en-US,es,fr-FR,it", string.Join(',', locales.Select(l => l!["locale"]!.GetValue<string>())));
    Check.Equal("Titre", locales[2]!["title"]!.GetValue<string>()); Check.Json(result["shortDescription"], locales[2]!["shortDescription"]);
    Check.Equal("Resumen", locales[1]!["shortDescription"]!.GetValue<string>()); Check.Json(result["title"], locales[3]!["title"]);
    Check.Equal("Default changes", locales[2]!["changelog"]!.GetValue<string>()); Check.Equal("Version changes", result["changelog"]!.GetValue<string>());
    Check.True(result["screenshots"]![0]!.GetValue<string>().EndsWith("2.png"));
    Check.True(!f.Http.Calls.Any(c => c.Uri.AbsolutePath.EndsWith("41.txt")));
    foreach (var item in locales.OfType<JsonObject>()) foreach (var url in item["screenshots"]!.AsArray().Select(n => n!.GetValue<string>()).Append(item["icon"]!.GetValue<string>())) Check.True(url.Contains('/' + GithubFake.Sha + '/'));
    f.EmptyVersion = true; Check.Equal("Default changes", (await f.Fetch(fresh: true))!["changelog"]!.GetValue<string>());
    Check.Equal("Default changes", (await f.Fetch(null))!["changelog"]!.GetValue<string>());
});
Test("Fastlane cache clones, fresh same-version success/failure bypass and atomic secondary failure", async () =>
{
    var f = new GithubFake(); var first = (await f.Fetch())!; var count = f.Http.Calls.Count;
    first["title"] = "mutated"; f.FrenchTitle = "Updated";
    Check.Equal("Primary", (await f.Fetch())!["title"]!.GetValue<string>()); Check.Equal(count, f.Http.Calls.Count);
    Check.Equal("Updated", (await f.Fetch(fresh: true))!["localized_metadata"]![2]!["title"]!.GetValue<string>());
    f.FailSecondary = true; Check.True(await f.Fetch(fresh: true) is null);
    f.FailSecondary = false; count = f.Http.Calls.Count; Check.True(await f.Fetch() is null); Check.Equal(count, f.Http.Calls.Count);
    Check.True(await f.Fetch(fresh: true) is not null);
    f.MissingShots = true; Check.True(await f.Fetch(fresh: true) is null);
});
Test("Fastlane singleflight, cancellation isolation and fresh bypass of pending cache", async () =>
{
    var f = new GithubFake(); var normal = f.Http.Respond;
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var roots = 0;
    f.Http.Respond = async request =>
    {
        if (request.Uri.AbsolutePath == "/repos/test/app" && Interlocked.Increment(ref roots) == 1)
        { entered.SetResult(); await release.Task; }
        return await normal(request);
    };
    var pending = f.Fetch(); await entered.Task;
    using var cancellation = new CancellationTokenSource();
    var canceled = f.Service.FetchAsync("https://github.com/test/app.git", "42", cancellationToken: cancellation.Token);
    cancellation.Cancel(); await Check.Throws<OperationCanceledException>(() => canceled);
    var shared = f.Fetch(); Check.Equal(1, f.Http.Calls.Count);
    f.FrenchTitle = "Fresh"; var fresh = await f.Fetch(fresh: true); Check.True(fresh is not null);
    f.FrenchTitle = "Older pending completion"; release.SetResult();
    Check.True(await pending is not null); Check.Json(await pending, await shared);
    var count = f.Http.Calls.Count; Check.Json(fresh, await f.Fetch()); Check.Equal(count, f.Http.Calls.Count);
});
Test("Fastlane rejects unsafe repositories without HTTP", async () =>
{
    var f = new GithubFake();
    foreach (var repo in new[] { "http://github.com/a/b", "https://evil.test/a/b", "https://github.com/a/b/tree/main", "https://user:secret@github.com/a/b", "https://github.com/a/b?x=1", "https://github.com:443/a/b", "https://github.com/a/../b" }) Check.True(await f.Service.FetchAsync(repo, "42") is null);
    Check.Equal(0, f.Http.Calls.Count);
});
Test("Enrichment uses primary icon, preserves releases/author and never mutates inputs", async () =>
{
    var f = new GithubFake(); var input = JsonNode.Parse("""[{"name":"Stored","author":"Author","version":"1","icon_url":"old","repo_url":"https://github.com/test/app","platforms":[{"platform":"Android","version_code":42,"download_url":"apk","listing_metadata":{"custom":true}},{"platform":"Web","listing_metadata":{"title":"Web"}}]}]""")!.AsArray();
    var snapshot = input.DeepClone(); var output = await f.Service.EnrichAppsAsync(input); var app = output[0]!;
    Check.True(app["icon_url"]!.GetValue<string>().EndsWith("en-US/images/icon.webp")); Check.Json(app["icon_url"], app["platforms"]![0]!["listing_metadata"]!["icon"]);
    Check.Json(app["localized_metadata"], app["platforms"]![0]!["listing_metadata"]!["localized_metadata"]);
    Check.Equal("Author", app["author"]!.GetValue<string>()); Check.Equal("1", app["version"]!.GetValue<string>());
    Check.Equal(42, app["platforms"]![0]!["version_code"]!.GetValue<int>()); Check.Equal("apk", app["platforms"]![0]!["download_url"]!.GetValue<string>());
    Check.True(app["platforms"]![0]!["listing_metadata"]!["custom"]!.GetValue<bool>()); Check.Json(input[0]!["platforms"]![1], app["platforms"]![1]); Check.Json(snapshot, input);
    f.FailSecondary = true; await f.Fetch(fresh: true); Check.Json(snapshot, await f.Service.EnrichAppsAsync(input)); Check.Json(snapshot, input);
});
Test("Published sync merges app/Android locales and canonical profile; repeat is a no-op", async () =>
{
    var db = new DatabaseFake(); var metadata = new MetadataFake(); var sync = Sync(db, metadata); var before = db.Tables["store_apps"][0]!.DeepClone();
    var result = await sync.SyncRecordAsync("store_app_platforms", "android"); Check.True(result["changed"]!.GetValue<bool>()); Check.Equal(2, db.Writes.Count);
    var app = db.Tables["store_apps"][0]!; var platform = db.Tables["store_app_platforms"][0]!;
    Check.Equal("Canonical", app["developer_name"]!.GetValue<string>()); Check.Equal("icon", app["icon_url"]!.GetValue<string>());
    Check.Json(Fixtures.Metadata()["localized_metadata"], app["localized_metadata"]); Check.Json(app["localized_metadata"], platform["listing_metadata"]!["localized_metadata"]);
    Check.True(platform["listing_metadata"]!["custom"]!.GetValue<bool>());
    foreach (var key in new[] { "version", "version_code", "author", "user_id", "status", "developer_id", "updated_at" }) Check.Json(before[key], app[key]);
    Check.Equal("apk", platform["download_url"]!.GetValue<string>());
    var listing = platform["listing_metadata"]!.AsObject(); platform["listing_metadata"] = new JsonObject(listing.Reverse().Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
    Check.True(!(await sync.SyncRecordAsync("store_apps", "app"))["changed"]!.GetValue<bool>()); Check.Equal(2, db.Writes.Count); Check.Equal(2, metadata.Calls);
});
Test("Submission sync preserves publication, author, version and other platforms; same-version refresh", async () =>
{
    var db = new DatabaseFake(); var metadata = new MetadataFake(); var sync = Sync(db, metadata); var published = db.Tables["store_apps"].DeepClone(); var before = db.Tables["luma_submissions"][0]!.DeepClone();
    await sync.SyncRecordAsync("luma_submissions", "sub"); Check.True(!(await sync.SyncRecordAsync("luma_submissions", "sub"))["changed"]!.GetValue<bool>());
    metadata.Fetch = () => { var m = Fixtures.Metadata(); m["title"] = "Updated"; return m; };
    await sync.SyncRecordAsync("luma_submissions", "sub"); var sub = db.Tables["luma_submissions"][0]!;
    Check.Equal("Updated", sub["name"]!.GetValue<string>()); Check.Json(sub["localized_metadata"], sub["platforms"]![0]!["metadata"]!["localized_metadata"]);
    Check.True(sub["platforms"]![0]!["metadata"]!["custom"]!.GetValue<bool>());
    foreach (var key in new[] { "status", "version_code", "user_id", "author" }) Check.Json(before[key], sub[key]);
    Check.Json(before["platforms"]![1], sub["platforms"]![1]); Check.Equal("apk", sub["platforms"]![0]!["downloadUrl"]!.GetValue<string>());
    Check.Json(published, db.Tables["store_apps"]); Check.True(db.Writes.All(w => w.Table == "luma_submissions")); Check.Equal(3, metadata.Calls);
    var query = db.Writes[0].Query; Check.Equal("is.null", query["updated_at"]); Check.Equal("eq.true", query["separate_platform_repos"]);
    foreach (var field in new[] { "platforms", "localized_metadata", "description", "screenshots", "name" }) Check.True(!query.ContainsKey(field));
});
Test("Dry run, inactive records, missing Android and unsupported tables perform no writes", async () =>
{
    var db = new DatabaseFake(); var metadata = new MetadataFake(); var sync = Sync(db, metadata);
    Check.True((await sync.SyncRecordAsync("store_apps", "app", false))["changed"]!.GetValue<bool>()); await sync.SyncAllAsync(); Check.Equal(0, db.Writes.Count);
    var calls = metadata.Calls;
    foreach (var status in new[] { "Draft", "Archived" }) { db.Tables["luma_submissions"][0]!["status"] = status; Check.Equal("inactive", (await sync.SyncRecordAsync("luma_submissions", "sub"))["skipped"]!.GetValue<string>()); }
    db.Tables["store_app_platforms"].Clear(); Check.Equal("no Android artifact", (await sync.SyncRecordAsync("store_apps", "app"))["skipped"]!.GetValue<string>());
    Check.Equal(calls, metadata.Calls); await Check.Throws<ArgumentException>(() => sync.SyncRecordAsync("auth.users", "app")); Check.Equal(0, db.Writes.Count);
});
Test("Incomplete metadata and stale snapshots/guards fail before overwrite", async () =>
{
    foreach (var variant in new[] { "null", "locales", "changelog", "secondary", "throw" })
    {
        var db = new DatabaseFake(); var metadata = new MetadataFake { Fetch = () => { if (variant == "throw") throw new InvalidOperationException("remote failed"); if (variant == "null") return null; var m = Fixtures.Metadata(); if (variant == "locales") m["localized_metadata"] = new JsonArray(); if (variant == "changelog") m["changelog"] = ""; if (variant == "secondary") m["localized_metadata"]![1]!["title"] = ""; return m; } };
        await Check.Throws<InvalidOperationException>(() => Sync(db, metadata).SyncRecordAsync("store_apps", "app")); Check.Equal(0, db.Writes.Count);
    }
    var stale = new DatabaseFake(); var fake = new MetadataFake { Fetch = () => { stale.Tables["luma_submissions"][0]!["platforms"]![0]!["repoUrl"] = "changed"; return Fixtures.Metadata(); } };
    await Check.Throws<InvalidOperationException>(() => Sync(stale, fake).SyncRecordAsync("luma_submissions", "sub"), "stale snapshot"); Check.Equal(0, stale.Writes.Count);
    foreach (var table in new[] { "store_apps", "luma_submissions" })
    {
        var db = new DatabaseFake(); db.BeforePatch = t => db.Tables[t][0]!["version_code"] = 43;
        await Check.Throws<InvalidOperationException>(() => Sync(db, new MetadataFake()).SyncRecordAsync(table, table == "store_apps" ? "app" : "sub"), "stale"); Check.Equal(0, db.Writes.Count);
    }
});
Test("Published partial failure propagates; retry repairs platform listing", async () =>
{
    var db = new DatabaseFake(); var sync = Sync(db, new MetadataFake()); db.BeforePatch = t => { if (t == "store_app_platforms") throw new InvalidOperationException("listing denied"); };
    await Check.Throws<InvalidOperationException>(() => sync.SyncRecordAsync("store_apps", "app"), "listing denied"); Check.Equal(1, db.Writes.Count);
    db.BeforePatch = null; await sync.SyncRecordAsync("store_apps", "app"); Check.Equal(2, db.Writes.Count);
});

using var resultServices = new ServiceCollection().AddLogging().AddRouting().AddOptions().BuildServiceProvider();
JsonObject Event(string table = "luma_submissions", string type = "INSERT") => new() { ["schema"] = "public", ["table"] = table, ["type"] = type, ["record"] = new JsonObject { ["id"] = Fixtures.Id, ["name"] = "UNTRUSTED" } };
DefaultHttpContext Context(string body, string auth = "Bearer test-secret")
{
    var c = new DefaultHttpContext { RequestServices = resultServices }; c.Request.Headers.Authorization = auth; c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body)); c.Response.Body = new MemoryStream(); return c;
}
async Task<string> Execute(DefaultHttpContext context, IResult result)
{
    await result.ExecuteAsync(context); Check.Equal("no-store", context.Response.Headers.CacheControl.ToString()); context.Response.Body.Position = 0; return await new StreamReader(context.Response.Body).ReadToEndAsync();
}
Test("Webhook missing configuration/auth, invalid table/schema/type/id and malformed JSON reject", async () =>
{
    using var http = new HttpFake(); var fake = new SyncFake();
    foreach (var (secret, auth, status) in new (string?, string, int)[] { (null, "", 503), ("test-secret", "", 401), ("test-secret", "Bearer wrong", 401), ("test-secret", "bearer test-secret", 401) })
    {
        var c = Context(Event().ToJsonString(), auth); var db = new SupabaseRestClient(http, Fixtures.Config(("LUMASTORE_METADATA_WEBHOOK_SECRET", secret)));
        await Execute(c, await MetadataEndpoints.HandleWebhookAsync(c, db, fake, NullLogger<MetadataSyncService>.Instance)); Check.Equal(status, c.Response.StatusCode);
    }
    var invalid = new List<string> { "", "{", "null", "[]", "{}" };
    foreach (var (key, value) in new[] { ("table", "auth.users"), ("schema", "private"), ("type", "DELETE") }) { var e = Event(); e[key] = value; invalid.Add(e.ToJsonString()); }
    foreach (JsonNode? id in new JsonNode?[] { JsonValue.Create("bad"), JsonValue.Create(123), null }) { var e = Event(); e["record"]!["id"] = id; invalid.Add(e.ToJsonString()); }
    foreach (var body in invalid) { var c = Context(body); await Execute(c, await MetadataEndpoints.HandleWebhookAsync(c, new SupabaseRestClient(http, Fixtures.Config()), fake, NullLogger<MetadataSyncService>.Instance)); Check.Equal(400, c.Response.StatusCode); }
    Check.Equal(0, fake.Calls.Count); Check.Equal(0, http.Calls.Count);
});
Test("Webhook accepts all six events using identity only and awaits synchronization", async () =>
{
    using var http = new HttpFake(); var fake = new SyncFake(); var db = new SupabaseRestClient(http, Fixtures.Config());
    foreach (var table in new[] { "store_apps", "store_app_platforms", "luma_submissions" }) foreach (var type in new[] { "INSERT", "UPDATE" })
    {
        var c = Context(Event(table, type).ToJsonString()); var body = await Execute(c, await MetadataEndpoints.HandleWebhookAsync(c, db, fake, NullLogger<MetadataSyncService>.Instance));
        Check.Equal(200, c.Response.StatusCode); Check.True(JsonNode.Parse(body)!["ok"]!.GetValue<bool>()); Check.Equal((table, Fixtures.Id, true), fake.Calls.Last()); Check.True(!body.Contains("UNTRUSTED"));
    }
    var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously); fake.Run = () => pending.Task;
    var context = Context(Event().ToJsonString()); var completion = MetadataEndpoints.HandleWebhookAsync(context, db, fake, NullLogger<MetadataSyncService>.Instance);
    Check.True(!completion.IsCompleted); pending.SetResult(new JsonObject { ["changed"] = false }); await Execute(context, await completion); Check.Equal(200, context.Response.StatusCode);
});
Test("Webhook failures return constant retry response without secrets, including awaited failures", async () =>
{
    using var http = new HttpFake(); var fake = new SyncFake();
    var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously); fake.Run = () => pending.Task;
    var c = Context(Event().ToJsonString()); var task = MetadataEndpoints.HandleWebhookAsync(c, new SupabaseRestClient(http, Fixtures.Config()), fake, NullLogger<MetadataSyncService>.Instance);
    Check.True(!task.IsCompleted); pending.SetException(new Exception("PRIVATE test-secret eyJluma-service")); var body = await Execute(c, await task); Check.Equal(503, c.Response.StatusCode);
    Check.Equal("Metadata sync failed or incomplete; retry this event", JsonNode.Parse(body)!["error"]!.GetValue<string>()); Check.True(!body.Contains("PRIVATE") && !body.Contains("test-secret"));
    c = Context(Event().ToJsonString()); var missing = new SupabaseRestClient(http, Fixtures.Config(("LUMASTORE_SUPABASE_SERVICE_ROLE_KEY", null)));
    Check.Equal(body, await Execute(c, await MetadataEndpoints.HandleWebhookAsync(c, missing, fake, NullLogger<MetadataSyncService>.Instance))); Check.Equal(503, c.Response.StatusCode); Check.Equal(1, fake.Calls.Count);
});
Test("Actual endpoint mapping binds DI and serves loopback POST; rejects wrong method", async () =>
{
    var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
    using var fakeHttp = new HttpFake(); var fakeSync = new SyncFake();
    builder.Services.AddSingleton(new SupabaseRestClient(fakeHttp, Fixtures.Config())); builder.Services.AddSingleton<IMetadataSyncService>(fakeSync);
    await using var app = builder.Build(); app.MapMetadataEndpoints(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await app.StartAsync(timeout.Token);
    try
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(5) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v2/lumastore/metadata/webhook") { Content = new StringContent(Event().ToJsonString(), Encoding.UTF8, "application/json") }; request.Headers.Authorization = new("Bearer", "test-secret");
        using var response = await client.SendAsync(request, timeout.Token); Check.Equal(200, (int)response.StatusCode); Check.True(JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token))!["ok"]!.GetValue<bool>()); Check.Equal(1, fakeSync.Calls.Count);
        using var wrong = await client.GetAsync("/v2/lumastore/metadata/webhook", timeout.Token); Check.Equal(405, (int)wrong.StatusCode); Check.Equal(0, fakeHttp.Calls.Count);
    }
    finally { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await app.StopAsync(stop.Token); }
});

var failed = 0;
foreach (var (name, run) in tests)
{
    try { await run().WaitAsync(TimeSpan.FromSeconds(20)); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.Error.WriteLine("FAIL " + name + "\n" + error); }
}
Console.WriteLine($"{tests.Count - failed}/{tests.Count} regression cases passed; {Check.Assertions} assertions; {failed} failed.");
return failed == 0 ? 0 : 1;
