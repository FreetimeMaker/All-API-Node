using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AllApi.Infrastructure;
using AllApi.Metadata;
using Microsoft.Extensions.Configuration;

namespace Regression;

static class Check
{
    public static int Assertions;
    public static void True(bool condition, string message = "Assertion failed") { Assertions++; if (!condition) throw new Exception(message); }
    public static void Equal<T>(T expected, T actual) => True(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}; actual {actual}");
    public static void Json(JsonNode? expected, JsonNode? actual) => True(JsonNode.DeepEquals(expected, actual), $"Expected {expected}; actual {actual}");
    public static async Task<T> Throws<T>(Func<Task> action, string? text = null) where T : Exception
    {
        try { await action(); } catch (T error) { True(text is null || error.Message.Contains(text), error.Message); return error; }
        throw new Exception($"Expected {typeof(T).Name}");
    }
}

sealed record Request(string Method, Uri Uri, string? Key, string? Bearer, string? Prefer, string Body);
sealed class HttpFake : HttpMessageHandler, IHttpClientFactory
{
    public readonly List<Request> Calls = [];
    public Func<Request, Task<HttpResponseMessage>> Respond = _ => throw new Exception("Unexpected HTTP request");
    private HttpClient? client;
    public HttpClient CreateClient(string name) => client ??= new HttpClient(this, false);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var captured = new Request(request.Method.Method, request.RequestUri!, request.Headers.TryGetValues("apikey", out var keys) ? keys.Single() : null,
            request.Headers.Authorization?.ToString(), request.Headers.TryGetValues("Prefer", out var preferences) ? preferences.Single() : null,
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        lock (Calls) Calls.Add(captured);
        var response = await Respond(captured);
        response.RequestMessage ??= request;
        return response;
    }
    public static HttpResponseMessage Reply(string body, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    public static HttpResponseMessage Reply(JsonNode body) => Reply(body.ToJsonString());
}

static class Fixtures
{
    public const string Id = "ce113263-48cb-48ac-a77e-59e751607667";
    public static IConfiguration Config(params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?> { ["SUPABASE_URL"] = "https://public.test", ["SUPABASE_ANON_KEY"] = "sb_publishable_public", ["SUPABASE_SERVICE_ROLE_KEY"] = "eyJgeneral-service", ["LUMASTORE_SUPABASE_URL"] = "https://luma.test", ["LUMASTORE_SUPABASE_PUBLISHABLE_KEY"] = "sb_publishable_luma", ["LUMASTORE_SUPABASE_SERVICE_ROLE_KEY"] = "eyJluma-service", ["GITHUB_TOKEN"] = "github-private", ["LUMASTORE_METADATA_WEBHOOK_SECRET"] = "test-secret" };
        foreach (var (key, value) in overrides) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
    public static JsonObject Metadata()
    {
        var locale = JsonNode.Parse("""{"locale":"en-US","title":"New","shortDescription":"Short","fullDescription":"Full","changelog":"Changes","screenshots":["shot"],"icon":"icon"}""")!.AsObject();
        var result = locale.DeepClone().AsObject();
        var german = locale.DeepClone(); german["locale"] = "de-DE";
        result["localized_metadata"] = new JsonArray(locale, german); result["commitSha"] = new string('a', 40); result["branch"] = "main";
        return result;
    }
}

sealed class MetadataFake : IFastlaneMetadataService
{
    public int Calls;
    public Func<JsonObject?> Fetch = Fixtures.Metadata;
    public Task<JsonObject?> FetchAsync(string? repository, string? versionCode, bool fresh = false, CancellationToken cancellationToken = default)
    { Calls++; Check.Equal("repo", repository); Check.Equal("42", versionCode); Check.True(fresh, "Sync must bypass cache"); return Task.FromResult(Fetch()); }
    public Task<JsonArray> EnrichAppsAsync(JsonArray apps, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

sealed class SyncFake : IMetadataSyncService
{
    public readonly List<(string Table, string Id, bool Apply)> Calls = [];
    public Func<Task<JsonObject>> Run = () => Task.FromResult(new JsonObject { ["changed"] = true, ["locales"] = new JsonArray("en-US", "de-DE") });
    public Task<JsonObject> SyncRecordAsync(string table, string id, bool apply = true, CancellationToken cancellationToken = default)
    { Calls.Add((table, id, apply)); return Run(); }
    public Task<JsonArray> SyncAllAsync(bool apply = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

sealed class DatabaseFake
{
    public readonly HttpFake Http = new();
    public readonly Dictionary<string, JsonArray> Tables = new()
    {
        ["store_apps"] = JsonNode.Parse("""[{"id":"app","developer_id":"dev","developer_name":"Old","status":"Published","version_code":42,"version":"1.2","author":"Author","updated_at":null,"archived_at":null,"user_id":"owner"}]""")!.AsArray(),
        ["store_app_platforms"] = JsonNode.Parse("""[{"id":"android","app_id":"app","platform":"Android","repo_url":"repo","version_code":42,"download_url":"apk","listing_metadata":{"custom":true}}]""")!.AsArray(),
        ["luma_developer_profiles"] = JsonNode.Parse("""[{"developer_id":"dev","display_name":" Canonical "}]""")!.AsArray(),
        ["luma_submissions"] = JsonNode.Parse("""[{"id":"sub","status":"Pending","version_code":42,"author":"Author","user_id":"owner","updated_at":null,"separate_platform_repos":true,"platforms":[{"platform":"Android","repoUrl":"repo","versionCode":42,"metadata":{"custom":true},"downloadUrl":"apk"},{"platform":"Web","metadata":{"title":"Web"}}]}]""")!.AsArray()
    };
    public readonly List<(string Table, JsonObject Patch, Dictionary<string, string> Query)> Writes = [];
    public Action<string>? BeforePatch;
    public DatabaseFake() { Http.Respond = Handle; }
    public SupabaseRestClient Client => new(Http, Fixtures.Config());
    public static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
    private Task<HttpResponseMessage> Handle(Request request)
    {
        Check.Equal("luma.test", request.Uri.Host);
        var table = request.Uri.Segments.Last();
        Check.True(Tables.ContainsKey(table), "Unexpected table " + table);
        var query = Query(request.Uri);
        if (request.Method == "PATCH") BeforePatch?.Invoke(table);
        var rows = Tables[table].OfType<JsonObject>().Where(row => query.All(pair => pair.Key is "select" or "order" or "offset" or "limit" ||
            (pair.Value == "is.null" ? row[pair.Key] is null : pair.Value.StartsWith("eq.") && (row[pair.Key] is JsonValue v && (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) == (pair.Value[3..].StartsWith('"') ? JsonNode.Parse(pair.Value[3..])!.GetValue<string>() : pair.Value[3..]))))).ToArray();
        if (request.Method == "PATCH")
        {
            Check.Equal("eyJluma-service", request.Key); Check.Equal("Bearer eyJluma-service", request.Bearer); Check.Equal("return=representation", request.Prefer);
            var patch = JsonNode.Parse(request.Body)!.AsObject();
            if (rows.Length > 0) Writes.Add((table, patch.DeepClone().AsObject(), query));
            foreach (var row in rows) foreach (var pair in patch) row[pair.Key] = pair.Value?.DeepClone();
        }
        else Check.Equal("GET", request.Method);
        return Task.FromResult(HttpFake.Reply(new JsonArray(rows.Select(r => r.DeepClone()).ToArray())));
    }
}
