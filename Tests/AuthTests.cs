using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AllApi.Features;
using AllApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Regression;

public static class AuthTests
{
    private const string Identity = "a1111111-1111-4111-8111-111111111111";
    private const string Foreign = "b2222222-2222-4222-8222-222222222222";
    private const string Token = "auth-user-token";
    private const string Secret = "private-upstream-secret";

    public static void Register(List<(string Name, Func<Task> Run)> tests)
    {
        foreach (var version in new[] { "v1", "v2" })
        {
            var root = $"/{version}/auth";
            void Test(string name, Func<HttpClient, HttpFake, Task> run) =>
                tests.Add(($"Auth {version}: {name}", () => WithServer(run)));

            Test("me and linked accounts read current Supabase identities across both wrappers without caching", async (client, fake) =>
            {
                var user = User();
                fake.Respond = request => { UserRequest(request); return Task.FromResult(HttpFake.Reply(user.DeepClone())); };
                foreach (var prefix in new[] { root, root == "/v1/auth" ? "/v2/auth" : "/v1/auth", root })
                {
                    using var me = await Send(client, HttpMethod.Get, prefix + "/me");
                    Check.Equal(200, (int)me.StatusCode);
                    var body = await Json(me);
                    Check.Json(user, body?["user"]);
                    Check.Json(user["identities"], body?["linkedAccounts"]);
                    using var linked = await Send(client, HttpMethod.Get, prefix + "/linked-accounts");
                    Check.Equal(200, (int)linked.StatusCode);
                    body = await Json(linked);
                    Check.Equal(user["identities"]!.AsArray().Count, body!["count"]!.GetValue<int>());
                    Check.Json(user["identities"], body["accounts"]);
                    user["identities"] = new JsonArray();
                }
                Check.Equal(6, fake.Calls.Count);
            });

            Test("link initiates Supabase manual authorization and never invents an identity", async (client, fake) =>
            {
                fake.Respond = request =>
                {
                    Credentials(request);
                    Check.Equal("GET", request.Method);
                    if (request.Uri.AbsolutePath == "/auth/v1/user") return Task.FromResult(HttpFake.Reply(User()));
                    Check.Equal("/auth/v1/user/identities/authorize", request.Uri.AbsolutePath);
                    var query = QueryHelpers.ParseQuery(request.Uri.Query);
                    Check.Equal("custom:codeberg", query["provider"].ToString());
                    Check.Equal("true", query["skip_http_redirect"].ToString());
                    Check.Equal("https://allowed.test/finish", query["redirect_to"].ToString());
                    return Task.FromResult(HttpFake.Reply("{\"url\":\"https://public.test/manual-link\"}"));
                };
                using var response = await Send(client, HttpMethod.Post, root + "/link-account", new JsonObject
                { ["provider"] = "custom:codeberg", ["redirectTo"] = "https://allowed.test/finish" });
                Check.Equal(200, (int)response.StatusCode);
                Check.Json(JsonNode.Parse("""{"message":"Identity linking initiated","provider":"custom:codeberg","redirectUrl":"https://public.test/manual-link"}"""), await Json(response));
                Check.Equal(2, fake.Calls.Count);
                using var linked = await Send(client, HttpMethod.Get, root + "/linked-accounts");
                Check.Equal(200, (int)linked.StatusCode);
                Check.Json(User()["identities"], (await Json(linked))?["accounts"]);
            });

            Test("link rejects spoofed identity fields, unknown fields, invalid providers and unsafe redirects", async (client, fake) =>
            {
                fake.Respond = request => { UserRequest(request); return Task.FromResult(HttpFake.Reply(User())); };
                var bodies = new List<JsonObject>();
                foreach (var field in new[] { "accountId", "providerUserId", "metadata", "unknown" })
                    bodies.Add(new JsonObject { ["provider"] = "github", [field] = "spoof" });
                foreach (var provider in new[] { "", " ", "github/google", "github?admin=true", "1github" })
                    bodies.Add(new JsonObject { ["provider"] = provider });
                bodies.Add(new JsonObject());
                bodies.Add(new JsonObject { ["provider"] = 42 });
                foreach (var redirect in new[] { "https://evil.test/", "//evil.test/", "javascript:alert(1)", "https://allowed.test.evil.test/", "https://user@allowed.test/", "https://allowed.test/\\evil" })
                    bodies.Add(new JsonObject { ["provider"] = "github", ["redirectTo"] = redirect });
                foreach (var body in bodies)
                {
                    using var response = await Send(client, HttpMethod.Post, root + "/link-account", body);
                    Check.Equal(400, (int)response.StatusCode);
                }
                Check.True(fake.Calls.All(r => r.Uri.AbsolutePath == "/auth/v1/user"), "Rejected links must not initiate authorization");
            });

            Test("unlink requires the exact owned identity_id and forwards the user's token", async (client, fake) =>
            {
                fake.Respond = request =>
                {
                    Credentials(request);
                    if (request.Method == "GET") { UserRequest(request); return Task.FromResult(HttpFake.Reply(User())); }
                    Check.Equal("DELETE", request.Method);
                    Check.Equal("/auth/v1/user/identities/" + Identity, request.Uri.AbsolutePath);
                    return Task.FromResult(HttpFake.Reply("{}"));
                };
                foreach (var (id, status) in new[] { ("not-a-uuid", 400), ("github", 400), (Foreign, 404), (Fixtures.Id, 404), (Identity, 200) })
                {
                    using var response = await Send(client, HttpMethod.Delete, root + "/link-account/" + id);
                    Check.Equal(status, (int)response.StatusCode);
                    if (status == 200) Check.True((await Json(response))?["message"] is not null);
                }
                Check.Equal(1, fake.Calls.Count(r => r.Method == "DELETE"));
            });

            Test("all protected operations reject missing and invalid bearer without revocation", async (client, fake) =>
            {
                fake.Respond = request => { UserRequest(request); return Task.FromResult(HttpFake.Reply("{\"message\":\"" + Secret + "\"}", 401)); };
                foreach (var (method, path) in Protected(root))
                {
                    using var missing = await Send(client, method, path, new JsonObject { ["provider"] = "github" }, token: null);
                    Check.Equal(401, (int)missing.StatusCode);
                    Check.Equal(0, fake.Calls.Count);
                }
                foreach (var (method, path) in Protected(root))
                {
                    using var invalid = await Send(client, method, path, new JsonObject { ["provider"] = "github" });
                    await Error(invalid, 401);
                }
                Check.True(fake.Calls.All(r => r.Method == "GET" && r.Uri.AbsolutePath == "/auth/v1/user"));
            });

            Test("logout validates then revokes globally, with no best-effort success", async (client, fake) =>
            {
                var status = 200;
                fake.Respond = request =>
                {
                    Credentials(request);
                    if (request.Method == "GET") { UserRequest(request); return Task.FromResult(HttpFake.Reply(User())); }
                    Check.Equal("POST", request.Method);
                    Check.Equal("/auth/v1/logout", request.Uri.AbsolutePath);
                    Check.Equal("global", QueryHelpers.ParseQuery(request.Uri.Query)["scope"].ToString());
                    return Task.FromResult(HttpFake.Reply("{\"message\":\"" + Secret + "\"}", status));
                };
                using (var success = await Send(client, HttpMethod.Post, root + "/logout"))
                    Check.Equal(200, (int)success.StatusCode);
                foreach (var (upstream, expected) in new[] { (401, 401), (403, 403), (422, 422), (503, 502) })
                {
                    status = upstream;
                    using var response = await Send(client, HttpMethod.Post, root + "/logout");
                    await Error(response, expected);
                }
                Check.Equal(10, fake.Calls.Count);
            });

            Test("manual link and unlink propagate sanitized upstream errors rather than success", async (client, fake) =>
            {
                foreach (var (upstream, expected) in new[] { (400, 400), (401, 401), (403, 403), (409, 409), (422, 422), (429, 429), (503, 502) })
                {
                    fake.Respond = request =>
                    {
                        Credentials(request);
                        if (request.Uri.AbsolutePath == "/auth/v1/user") { UserRequest(request); return Task.FromResult(HttpFake.Reply(User())); }
                        Check.True((request.Method == "GET" && request.Uri.AbsolutePath == "/auth/v1/user/identities/authorize") ||
                            (request.Method == "DELETE" && request.Uri.AbsolutePath == "/auth/v1/user/identities/" + Identity));
                        return Task.FromResult(HttpFake.Reply("{\"message\":\"" + Secret + "\",\"error_code\":\"manual_linking_disabled\"}", upstream));
                    };
                    using var link = await Send(client, HttpMethod.Post, root + "/link-account", new JsonObject { ["provider"] = "github" });
                    await Error(link, expected);
                    using var unlink = await Send(client, HttpMethod.Delete, root + "/link-account/" + Identity);
                    await Error(unlink, expected);
                }
            });

            Test("authentication failures retain meaningful statuses without leaking upstream bodies", async (client, fake) =>
            {
                foreach (var (upstream, expected) in new[] { (401, 401), (403, 401), (429, 429), (503, 503) })
                {
                    fake.Respond = request => { UserRequest(request); return Task.FromResult(HttpFake.Reply("{\"message\":\"" + Secret + "\"}", upstream)); };
                    foreach (var (method, path) in Protected(root))
                    {
                        using var response = await Send(client, method, path, new JsonObject { ["provider"] = "github" });
                        await Error(response, expected);
                    }
                }
            });

            Test("login uses direct Supabase authorize URLs and safe redirects without outbound HTTP", async (client, fake) =>
            {
                foreach (var redirect in new[] { "/finish", "https://allowed.test/finish", "geoweather://auth/callback" })
                {
                    using var response = await Send(client, HttpMethod.Post, root + "/login", new JsonObject { ["provider"] = "github", ["redirectTo"] = redirect });
                    Check.Equal(200, (int)response.StatusCode);
                    var url = new Uri((await Json(response))!["redirectUrl"]!.GetValue<string>());
                    Check.Equal("https://public.test/auth/v1/authorize", url.GetLeftPart(UriPartial.Path));
                    var query = QueryHelpers.ParseQuery(url.Query);
                    Check.Equal("github", query["provider"].ToString());
                    Check.Equal(new Uri(client.BaseAddress!, redirect).AbsoluteUri, query["redirect_to"].ToString());
                }
                using (var get = await Send(client, HttpMethod.Get, root + "/login/github"))
                {
                    Check.Equal(302, (int)get.StatusCode);
                    Check.Equal("public.test", get.Headers.Location!.Host);
                }
                foreach (var field in new[] { "redirectTo", "next" })
                {
                    using var response = await Send(client, HttpMethod.Post, root + "/login", new JsonObject { ["provider"] = "github", [field] = "https://evil.test/" });
                    Check.Equal(400, (int)response.StatusCode);
                }
                using var page = await Send(client, HttpMethod.Get, root + "/callback");
                Check.Equal(200, (int)page.StatusCode);
                var html = await page.Content.ReadAsStringAsync();
                Check.True(!html.Contains("localStorage", StringComparison.OrdinalIgnoreCase), "Callback must not persist tokens in localStorage");
                Check.Equal(0, fake.Calls.Count);
            });

            tests.Add(($"Auth {version}: missing primary configuration returns 503 without outbound requests", () => WithServer(async (client, fake) =>
            {
                foreach (var (method, path) in Protected(root))
                {
                    using var response = await Send(client, method, path, new JsonObject { ["provider"] = "github" });
                    Check.Equal(503, (int)response.StatusCode);
                }
                using var config = await Send(client, HttpMethod.Get, root + "/config");
                Check.Equal(200, (int)config.StatusCode);
                Check.Equal(false, (await Json(config))!["configured"]!.GetValue<bool>());
                Check.Equal(0, fake.Calls.Count);
            }, configured: false)));
        }
    }

    private static IEnumerable<(HttpMethod Method, string Path)> Protected(string root) =>
    [
        (HttpMethod.Get, root + "/me"), (HttpMethod.Get, root + "/linked-accounts"),
        (HttpMethod.Post, root + "/link-account"), (HttpMethod.Delete, root + "/link-account/" + Identity),
        (HttpMethod.Post, root + "/logout")
    ];

    private static JsonObject User() => new()
    {
        ["id"] = Fixtures.Id, ["email"] = "owner@example.test",
        ["identities"] = new JsonArray(new JsonObject
        {
            ["identity_id"] = Identity, ["id"] = "provider-logical-id", ["user_id"] = Fixtures.Id,
            ["provider"] = "github", ["identity_data"] = new JsonObject { ["sub"] = "provider-logical-id" }
        })
    };

    private static void Credentials(Request request)
    {
        Check.Equal("https", request.Uri.Scheme);
        Check.Equal("public.test", request.Uri.Host);
        Check.Equal("sb_publishable_public", request.Key);
        Check.Equal("Bearer " + Token, request.Bearer);
    }

    private static void UserRequest(Request request)
    {
        Credentials(request);
        Check.Equal("GET", request.Method);
        Check.Equal("/auth/v1/user", request.Uri.AbsolutePath);
        Check.Equal("", request.Uri.Query);
    }

    private static async Task Error(HttpResponseMessage response, int status)
    {
        Check.Equal(status, (int)response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Check.True(!text.Contains(Secret, StringComparison.Ordinal), "Upstream error details must be sanitized");
        Check.True(!text.Contains("successful", StringComparison.OrdinalIgnoreCase), "Failed operations must not report success");
        Check.True(JsonNode.Parse(text)?["error"] is not null, "Errors must retain a JSON error envelope");
    }

    private static async Task<JsonNode?> Json(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync());

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, JsonObject? body = null, string? token = Token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null && method != HttpMethod.Get && method != HttpMethod.Delete)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task WithServer(Func<HttpClient, HttpFake, Task> run, bool configured = true)
    {
        using var fake = new HttpFake();
        var config = configured
            ? Fixtures.Config(("SUPABASE_ALLOWED_REDIRECT_ORIGINS", "https://allowed.test"))
            : Fixtures.Config(("SUPABASE_URL", null), ("SUPABASE_ANON_KEY", null), ("SUPABASE_PUBLISHABLE_KEY", null),
                ("SUPABASE_SERVICE_ROLE_KEY", null));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(new SupabaseRestClient(fake, config));
        await using var app = builder.Build();
        app.MapAuthEndpoints();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await app.StartAsync(deadline.Token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(5) };
            await run(client, fake).WaitAsync(deadline.Token);
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(shutdown.Token);
        }
    }
}
