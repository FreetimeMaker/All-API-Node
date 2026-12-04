using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AllApi.Features;
using AllApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Regression;

public static class GamesTests
{
    private const string Root = "/v2/lumastore/games";
    private const string Owner = "a1111111-1111-4111-8111-111111111111";
    private const string Origin = "https://api.free-time.me";
    private const string Columns =
        "id,developer_id,title,description,instructions,category,platform," +
        "play_url,download_url,cover_url,source_url,status,created_at," +
        "updated_at";

    public static void Register(List<(string Name, Func<Task> Run)> tests)
    {
        tests.Add(
            ("Games public list isolates credentials, publishes only, and " +
                 "selects stable explicit columns",
             async () =>
             {
                 await WithServer(
                     async (client, fake) =>
                     {
                         fake.Respond = request =>
                         {
                             PublicRead(request);
                             var q = DatabaseFake.Query(request.Uri);
                             Check.Equal(Columns, q["select"]);
                             Check.Equal("eq.published", q["status"]);
                             Check.Equal("created_at.desc,id.asc", q["order"]);
                             Check.Equal("100", q["limit"]);
                             Check.Equal("0", q["offset"]);
                             Check.True(
                                 !q.ContainsKey("platform"),
                                 "Default listing must include all platforms");
                             return Task.FromResult(HttpFake.Reply("[]"));
                         };
                         using var request = new HttpRequestMessage(
                             HttpMethod.Get, Root + "?status=draft");
                         request.Headers.Authorization =
                             new AuthenticationHeaderValue("Bearer",
                                                           "must-not-forward");
                         using var response = await client.SendAsync(request);
                         Check.Equal(200, (int)response.StatusCode);
                         Check.Json(
                             new JsonObject { ["games"] = new JsonArray() },
                             await Json(response));
                         Check.Equal(1, fake.Calls.Count);
                     },
                     service: false);
             }));
        tests.Add(
            ("Games list forwards validated filters, search and pagination " +
                 "bounds",
             async () =>
             {
                 await WithServer(
                     async (client, fake) =>
                     {
                         fake.Respond = request =>
                         {
                             PublicRead(request);
                             var q = DatabaseFake.Query(request.Uri);
                             Check.Equal("eq." + Fixtures.Id, q["id"]);
                             Check.Equal("eq.desktop", q["platform"]);
                             Check.Equal("eq.puzzle", q["category"]);
                             Check.Equal("eq.published", q["status"]);
                             Check.Equal("1", q["limit"]);
                             Check.Equal("7", q["offset"]);
                             Check.True(
                                 q.TryGetValue("or", out var search) &&
                                     search.Contains("title.ilike.") &&
                                     search.Contains("description.ilike.") &&
                                     search.Contains("chess"),
                                 "Search must cover title and description");
                             return Task.FromResult(HttpFake.Reply("[]"));
                         };
                         using var response = await client.GetAsync(
                             Root + "?id=" + Fixtures.Id +
                             ("&platform=desktop&category=puzzle&search=" +
                              "chess&limit=1&offset=7"));
                         Check.Equal(200, (int)response.StatusCode);
                         Check.Equal(1, fake.Calls.Count);
                     });
             }));
        tests.Add(("Games rejects invalid query bounds, enums and IDs before " +
                       "backend access",
                   async () =>
                   {
                       await WithServer(
                           async (client, fake) =>
                           {
                               foreach (var suffix in new[] {
                                            "?id=not-a-uuid", "/not-a-uuid",
                                            "?limit=0", "?limit=101",
                                            "?limit=abc", "?offset=-1",
                                            "?offset=abc", "?platform=console",
                                            "?category=unknown"
                                        })
                               {
                                   using var response =
                                       await client.GetAsync(Root + suffix);
                                   Check.Equal(400, (int)response.StatusCode);
                               }
                               Check.Equal(0, fake.Calls.Count);
                           });
                   }));
        tests.Add(
            ("Games details enforce published public reads and return game " +
                 "envelope or 404",
             async () =>
             {
                 await WithServer(
                     async (client, fake) =>
                     {
                         var found = true;
                         fake.Respond = request =>
                         {
                             PublicRead(request);
                             var q = DatabaseFake.Query(request.Uri);
                             Check.Equal(Columns, q["select"]);
                             Check.Equal("eq." + Fixtures.Id, q["id"]);
                             Check.Equal("eq.published", q["status"]);
                             return Task.FromResult(HttpFake.Reply(
                                 found ? "[{\"id\":\"" + Fixtures.Id +
                                             "\",\"status\":\"published\"}]"
                                       : "[]"));
                         };
                         using var response =
                             await client.GetAsync(Root + "/" + Fixtures.Id);
                         Check.Equal(200, (int)response.StatusCode);
                         Check.Equal(Fixtures.Id,
                                     (await Json(response))!["game"]!["id"]!
                                         .GetValue<string>());
                         found = false;
                         using var missing =
                             await client.GetAsync(Root + "/" + Fixtures.Id);
                         Check.Equal(404, (int)missing.StatusCode);
                     },
                     service: false);
             }));
        tests.Add((
            "Games writes require authentication and dedicated Luma service " +
                "credentials",
            async () =>
            {
                await WithServer(
                    async (client, fake) =>
                    {
                        using var response =
                            await Post(client, Valid(), authenticated: false);
                        Check.Equal(401, (int)response.StatusCode);
                        Check.Equal(0, fake.Calls.Count);
                        fake.Respond = request =>
                        {
                            Check.Equal("/auth/v1/user",
                                        request.Uri.AbsolutePath);
                            Check.Equal("luma.test", request.Uri.Host);
                            Check.Equal("Bearer player-token", request.Bearer);
                            return Task.FromResult(
                                HttpFake.Reply("{\"id\":\"" + Owner + "\"}"));
                        };
                        using var unavailable = await Post(client, Valid());
                        Check.Equal(503, (int)unavailable.StatusCode);
                        Check.True(fake.Calls.All(c => c.Uri.AbsolutePath ==
                                                       "/auth/v1/user"));
                    },
                    service: false);
                await WithServer(
                    async (client, fake) =>
                    {
                        fake.Respond = request =>
                        {
                            Check.Equal("/auth/v1/user",
                                        request.Uri.AbsolutePath);
                            return Task.FromResult(HttpFake.Reply(
                                "{\"message\":\"private auth details\"}", 401));
                        };
                        using var response = await Post(client, Valid());
                        Check.Equal(401, (int)response.StatusCode);
                        Check.True(fake.Calls.All(c => c.Uri.AbsolutePath ==
                                                       "/auth/v1/user"));
                    });
            }));
        tests.Add((
            "Games create and full replacement update derive owner and never " +
                "upsert",
            async () =>
            {
                await WithServer(
                    async (client, fake) =>
                    {
                        var missing = false;
                        fake.Respond = request =>
                        {
                            Check.Equal("luma.test", request.Uri.Host);
                            if (request.Uri.AbsolutePath == "/auth/v1/user")
                            {
                                Check.Equal("sb_publishable_luma", request.Key);
                                Check.Equal("Bearer player-token",
                                            request.Bearer);
                                return Task.FromResult(HttpFake.Reply(
                                    "{\"id\":\"" + Owner + "\"}"));
                            }
                            Check.Equal("/rest/v1/games",
                                        request.Uri.AbsolutePath);
                            Check.Equal("eyJluma-service", request.Key);
                            Check.Equal("Bearer eyJluma-service",
                                        request.Bearer);
                            Check.True(request.Prefer?.Contains(
                                           "return=representation") == true);
                            Check.True(
                                request.Prefer?.Contains("resolution=") != true,
                                "Writes must not use upsert");
                            var body = JsonNode.Parse(request.Body)!;

                            Check.Equal("Game",
                                        body["title"]!.GetValue<string>());
                            Check.True(
                                body.AsObject().ContainsKey("cover_url") &&
                                    body["cover_url"] is null,
                                "Replacement must clear omitted optional " +
                                    "values");
                            if (request.Method == "PATCH")
                            {
                                Check.True(
                                    !body.AsObject().ContainsKey(
                                        "developer_id"),
                                    "Updates must not change owner identity");
                                var q = DatabaseFake.Query(request.Uri);
                                Check.Equal("eq." + Fixtures.Id, q["id"]);
                                Check.Equal("eq." + Owner, q["developer_id"]);
                            }
                            else
                            {
                                Check.Equal("POST", request.Method);
                                Check.Equal(
                                    Owner,
                                    body["developer_id"]!.GetValue<string>());
                            }
                            return Task.FromResult(HttpFake.Reply(
                                missing
                                    ? "[]"
                                    : "[{\"id\":\"" + Fixtures.Id + "\"}]"));
                        };
                        using var created = await Post(client, Valid());
                        Check.Equal(201, (int)created.StatusCode);
                        var update = Valid();
                        update["id"] = Fixtures.Id;
                        using var updated = await Post(client, update);
                        Check.Equal(200, (int)updated.StatusCode);
                        missing = true;
                        using var absent = await Post(client, update);
                        Check.Equal(404, (int)absent.StatusCode);
                        Check.Equal(3,
                                    fake.Calls.Count(c => c.Uri.AbsolutePath ==
                                                          "/rest/v1/games"));
                    });
            }));
        tests.Add(
            ("Games POST rejects malformed JSON and invalid fields without " +
                 "database writes",
             async () =>
             {
                 await WithServer(
                     async (client, fake) =>
                     {
                         fake.Respond = request =>
                         {
                             Check.Equal("luma.test", request.Uri.Host);
                             Check.Equal("/auth/v1/user",
                                         request.Uri.AbsolutePath);
                             Check.Equal("Bearer player-token", request.Bearer);
                             return Task.FromResult(
                                 HttpFake.Reply("{\"id\":\"" + Owner + "\"}"));
                         };
                         using var malformed = new HttpRequestMessage(
                             HttpMethod.Post,
                             Root) { Content = new StringContent(
                                         "{\"title\":", Encoding.UTF8,
                                         "application/json") };
                         malformed.Headers.Authorization =
                             new AuthenticationHeaderValue("Bearer",
                                                           "player-token");
                         using var malformedResponse =
                             await client.SendAsync(malformed);
                         Check.Equal(400, (int)malformedResponse.StatusCode);
                         foreach (var field in new[] {
                                      "surprise", "developer_id", "created_at",
                                      "updated_at", "cover_url"
                                  })
                         {
                             var input = Valid();
                             input[field] = field == "cover_url"
                                                ? "https://127.0.0.1/cover.png"
                                                : "untrusted";
                             using var response = await Post(client, input);
                             Check.Equal(400, (int)response.StatusCode);
                             Check.True(
                                 (await Json(response))!["errors"]!.AsObject()
                                     .ContainsKey(field),
                                 "Missing field error for " + field);
                         }
                         Check.Equal(6, fake.Calls.Count);
                         Check.True(
                             fake.Calls.All(c => c.Uri.AbsolutePath ==
                                                 "/auth/v1/user"),
                             "Invalid input must never reach the database");
                     });
             }));
        tests.Add(
            ("Games validation rejects unknown, read-only, null and unsafe " +
                 "cover fields",
             () =>
             {
                 foreach (var field in new[] { "developer_id", "created_at",
                                               "updated_at", "surprise" })
                 {
                     var input = Valid();
                     input[field] = "untrusted";
                     Invalid(input, field);
                 }
                 foreach (var field in new[] { "title", "description",
                                               "instructions" })
                 {
                     var input = Valid();
                     input[field] = null;
                     Invalid(input, field);
                 }
                 foreach (var url in new[] {
                              "http://cdn.free-time.me/a.png",
                              "https://user:pass@cdn.free-time.me/a",
                              "https://localhost/a", "https://127.0.0.1/a",
                              "https://10.0.0.1/a", "https://[::1]/a",
                              "https://files.local/a",
                              "https://api.free-time.me/a",
                              "https://example.com/a",
                              "https://cdn.example.com/a"
                          })
                 {
                     var input = Valid();
                     input["cover_url"] = url;
                     Invalid(input, "cover_url");
                     Check.True(GameEndpoints.ValidateUrl(url, Origin) is null,
                                "Unsafe URL accepted: " + url);
                 }
                 Check.True(GameEndpoints.ValidateUrl(
                     "https://cdn.free-time.me/cover.png", Origin) is not null);
                 foreach (var input in new JsonNode?[] {
                              null, new JsonArray(), JsonValue.Create("text")
                          })
                     Check.True(GameEndpoints.ValidateInput(input, Origin)
                                    .Errors.Count > 0);
                 return Task.CompletedTask;
             }));
        tests.Add(
            ("Games validation distinguishes browser, published native and " +
                 "draft native links",
             () =>
             {
                 var browser = Valid();
                 browser.Remove("platform");
                 var result = GameEndpoints.ValidateInput(browser, Origin);
                 Check.Equal(0, result.Errors.Count);
                 Check.Equal("browser",
                             result.Data!["platform"]!.GetValue<string>());
                 browser["play_url"] = null;
                 Invalid(browser, "play_url");
                 browser = Valid();
                 browser["download_url"] = "https://cdn.free-time.me/game.zip";
                 Invalid(browser, "download_url");
                 foreach (var platform in new[] { "mobile", "desktop" })
                 {
                     var native = Valid();
                     native["platform"] = platform;
                     native["play_url"] = null;
                     Invalid(native, "download_url");
                     native["download_url"] =
                         "https://cdn.free-time.me/game.zip";
                     Check.Equal(0, GameEndpoints.ValidateInput(native, Origin)
                                        .Errors.Count);
                     native["play_url"] = "https://games.free-time.me/play";
                     Invalid(native, "play_url");
                     native["play_url"] = null;
                     native["download_url"] = null;
                     native["status"] = "draft";
                     Check.Equal(0, GameEndpoints.ValidateInput(native, Origin)
                                        .Errors.Count);
                 }
                 var unicode = Valid();
                 unicode["title"] =
                     "  " + string.Concat(Enumerable.Repeat("🎮", 120)) + "  ";
                 result = GameEndpoints.ValidateInput(unicode, Origin);
                 Check.Equal(0, result.Errors.Count);
                 Check.Equal(string.Concat(Enumerable.Repeat("🎮", 120)),
                             result.Data!["title"]!.GetValue<string>());
                 unicode["title"] = string.Concat(Enumerable.Repeat("🎮", 121));
                 Invalid(unicode, "title");
                 foreach (var field in new[] { "description", "instructions" })
                 {
                     var input = Valid();
                     input[field] = new string('a', 5000);
                     Check.Equal(0, GameEndpoints.ValidateInput(input, Origin)
                                        .Errors.Count);
                     input[field] = new string('a', 5001);
                     Invalid(input, field);
                 }
                 return Task.CompletedTask;
             }));
        tests.Add(
            ("Games backend failures are sanitized and never trigger URL " +
                 "fetching",
             async () =>
             {
                 await WithServer(
                     async (client, fake) =>
                     {
                         fake.Respond = request =>
                         {
                             Check.Equal("luma.test", request.Uri.Host);
                             if (request.Uri.AbsolutePath == "/auth/v1/user")
                                 return Task.FromResult(HttpFake.Reply(
                                     "{\"id\":\"" + Owner + "\"}"));
                             Check.Equal("/rest/v1/games",
                                         request.Uri.AbsolutePath);
                             return Task.FromResult(HttpFake.Reply(
                                 "{\"message\":\"TOP-SECRET backend " +
                                     "credentials\",\"code\":\"42501\"}",
                                 403));
                         };
                         using var read = await client.GetAsync(Root);
                         Check.Equal(500, (int)read.StatusCode);
                         Check.True(!(await read.Content.ReadAsStringAsync())
                                         .Contains("TOP-SECRET"));
                         using var write = await Post(client, Valid());
                         Check.Equal(500, (int)write.StatusCode);
                         Check.True(!(await write.Content.ReadAsStringAsync())
                                         .Contains("TOP-SECRET"));
                     });
             }));
    }

    private static JsonObject Valid() =>
        new() { ["title"] = " Game ",
                ["description"] = " Description ",
                ["instructions"] = " Play ",
                ["category"] = "arcade",
                ["platform"] = "browser",
                ["status"] = "published",
                ["play_url"] = "https://games.free-time.me/play" };

    private static void Invalid(JsonNode input, string field)
    {
        var result = GameEndpoints.ValidateInput(input, Origin);
        Check.True(result.Errors.ContainsKey(field),
                   "Expected validation error for " + field + ": " +
                       result.Errors);
    }

    private static void PublicRead(Request request)
    {
        Check.Equal("GET", request.Method);
        Check.Equal("luma.test", request.Uri.Host);
        Check.Equal("/rest/v1/games", request.Uri.AbsolutePath);
        Check.Equal("sb_publishable_luma", request.Key);
        Check.Equal<string?>(null, request.Bearer);
    }

    private static async Task<JsonNode?> Json(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync());

    private static async Task<HttpResponseMessage> Post(
        HttpClient client, JsonObject body, bool authenticated = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Root) {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8,
                                        "application/json")
        };
        if (authenticated)
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", "player-token");
        return await client.SendAsync(request);
    }

    private static async Task WithServer(Func<HttpClient, HttpFake, Task> run,
                                         bool service = true)
    {
        using var fake = new HttpFake();
        var config = service
                         ? Fixtures.Config()
                         : Fixtures.Config(
                               ("LUMASTORE_SUPABASE_SERVICE_ROLE_KEY", null));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(new SupabaseRestClient(fake, config));
        await using var app = builder.Build();
        app.MapGameEndpoints();
        using var deadline =
            new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await app.StartAsync(deadline.Token);
            var address = app.Services.GetRequiredService<IServer>()
                              .Features.Get<IServerAddressesFeature>()!
                              .Addresses.Single();
            using var client =
                new HttpClient { BaseAddress = new Uri(address),
                                 Timeout = TimeSpan.FromSeconds(5) };
            await run(client, fake).WaitAsync(deadline.Token);
        }
        finally
        {
            using var shutdown =
                new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(shutdown.Token);
        }
    }
}
