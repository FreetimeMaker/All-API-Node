using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllApi.Infrastructure;
using AllApi.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AllApi.Features;

public static class LumaEndpoints
{
    public static void MapLumaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v2/lumastore");
        group.MapGet("/apps", Apps);
        group.MapGet("/apps/{id}", App);
        group.MapGet("/developers/{id}", Developer);
        group.MapGet("/apps/{id}/ratings", Ratings);
        group.MapGet("/apps/{id}/reviews", Reviews);
        group.MapGet("/favorites/me", (HttpContext c, SupabaseRestClient db) =>
                                          Personal(c, db, "favorites"));
        group.MapGet("/ratings/me", (HttpContext c, SupabaseRestClient db) =>
                                        Personal(c, db, "ratings"));
        group.MapGet("/apps/{id}/favorite/me",
                     (string id, HttpContext c, SupabaseRestClient db) =>
                         Personal(c, db, "favorite", id));
        group.MapPut("/apps/{id}/favorite/me",
                     (string id, HttpContext c, SupabaseRestClient db) =>
                         Personal(c, db, "favorite", id));
        group.MapDelete("/apps/{id}/favorite/me",
                        (string id, HttpContext c, SupabaseRestClient db) =>
                            Personal(c, db, "favorite", id));
        group.MapGet("/apps/{id}/rating/me",
                     (string id, HttpContext c, SupabaseRestClient db) =>
                         Personal(c, db, "rating", id));
        group.MapPut("/apps/{id}/rating/me",
                     (string id, HttpContext c, SupabaseRestClient db) =>
                         Personal(c, db, "rating", id));
        group.MapDelete("/apps/{id}/rating/me",
                        (string id, HttpContext c, SupabaseRestClient db) =>
                            Personal(c, db, "rating", id));
        group.MapGet("/sources/resolve", ResolveSource);
    }

    private static List<KeyValuePair<string, string?>> Query(
        params(string Key, string? Value)[] values) =>
        values.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value))
            .ToList();
    private static string Text(JsonNode? node,
                               string key) => JsonTools.Text(node, key);
    private static JsonNode? Copy(JsonNode? node) => node?.DeepClone();
    private static JsonArray Rows(JsonNode? node) => node as JsonArray ??
                                                     new JsonArray();
    private static JsonObject? First(JsonNode? node) =>
        node is JsonObject obj
            ? obj
            : Rows(node).OfType<JsonObject>().FirstOrDefault();
    private static IResult Error(int status, string error,
                                 string? message = null) =>
        Results.Json(message is null ? new JsonObject { ["error"] = error }
                                     : new JsonObject { ["error"] = error,
                                                        ["message"] = message },
                     statusCode: status);
    private static int Status(Exception ex,
                              int fallback) => ex is ApiException api
                                                   ? api.StatusCode
                                                   : fallback;
    private static JsonNode? Nonempty(JsonNode? node) =>
        node is null || node.ToString().Length == 0 ? null : Copy(node);
    private static double Number(JsonNode? node) =>
        double.TryParse(node?.ToString(), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var n) &&
                double.IsFinite(n)
            ? n
            : 0;

    private static Task<JsonNode?> Get(
        SupabaseRestClient db, string table,
        List<KeyValuePair<string, string?>> query, CancellationToken ct,
        string? token = null) => db.SendAsync(HttpMethod.Get,
                                              "/rest/v1/" + table, query,
                                              luma: true, token: token,
                                              cancellationToken: ct);

    private static async Task<JsonObject> ResolveApp(SupabaseRestClient db,
                                                     string id,
                                                     CancellationToken ct,
                                                     string? token = null)
    {
        var uuid = Regex.IsMatch(id,
                                 @"\A[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}" +
                                     @"-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z",
                                 RegexOptions.IgnoreCase);
        return First(await Get(db, "store_apps",
                               Query(("select", "id,developer_id"),
                                     (uuid ? "id" : "package_name", "eq." + id),
                                     ("limit", "1")),
                               ct, token)) ??
               throw new ApiException(404, "App not found");
    }

    private static async Task<JsonArray> NormalizeApps(
        SupabaseRestClient db, FastlaneMetadataService metadata, JsonArray apps,
        string platform, CancellationToken ct)
    {
        var enriched =
            await metadata.EnrichAppsAsync(apps, cancellationToken: ct);
        var result = new JsonArray();
        foreach (var app in enriched.OfType<JsonObject>())
        {
            var normalized = (JsonObject)app.DeepClone();
            double count = 0;
            if (Text(app, "id").Length > 0)
            {
                try
                {
                    count = Number(await db.SendAsync(
                        HttpMethod.Post, "/rest/v1/rpc/luma_app_download_count",
                        body: new JsonObject { ["target_app_id"] =
                                                   Text(app, "id") },
                        luma: true, cancellationToken: ct));
                }
                catch (ApiException)
                { /* Public counts are best effort, never query raw download events. */
                }
            }
            normalized["download_count"] = count;
            var platforms =
                Rows(app["platforms"])
                    .OfType<JsonObject>()
                    .Where(p => Text(p, "platform")
                                    .Equals("android",
                                            StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            var selected =
                platform.Length == 0
                    ? platforms.FirstOrDefault()
                    : platforms.FirstOrDefault(
                          p => Text(p, "platform")
                                   .Equals(platform,
                                           StringComparison.OrdinalIgnoreCase));
            normalized["category"] =
                Copy((app["category"] as JsonObject)?["name"]);
            normalized["platform"] = Nonempty(selected?["platform"]);
            normalized["download_url"] = Nonempty(selected?["download_url"]);
            normalized["file_size_mb"] = Copy(selected?["file_size_mb"]);
            normalized["platforms"] =
                new JsonArray(platforms.Select(p => Copy(p)).ToArray());
            result.Add(normalized);
        }
        return result;
    }

    private static async Task<IResult> Apps(HttpContext context,
                                            SupabaseRestClient db,
                                            FastlaneMetadataService metadata)
    {
        if (!db.IsConfigured(luma: true))
            return Error(500, "Database connection failed");
        try
        {
            var q = Query(("select", "*,category:store_categories(name)," +
                                         "platforms:store_app_platforms(*)"),
                          ("archived_at", "is.null"));
            var category = context.Request.Query["category"].ToString();
            var search = context.Request.Query["search"].ToString();
            var platform = context.Request.Query["platform"].ToString();
            if (category.Length > 0)
                q.Add(new("category_id", "eq." + category));
            if (search.Length > 0)
                q.Add(new("name", "ilike.%" + search + "%"));
            var apps = await NormalizeApps(
                db, metadata,
                Rows(await Get(db, "store_apps", q, context.RequestAborted)),
                platform, context.RequestAborted);
            if (platform.Length > 0)
                apps = new JsonArray(
                    apps.OfType<JsonObject>()
                        .Where(
                            a => Rows(a["platforms"])
                                     .Any(p => Text(p, "platform")
                                                   .Equals(
                                                       platform,
                                                       StringComparison
                                                           .OrdinalIgnoreCase)))
                        .Select(a => Copy(a))
                        .ToArray());
            return Results.Json(apps);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(500, "Failed to fetch apps", ex.Message);
        }
    }

    private static async Task<IResult> App(string id, HttpContext context,
                                           SupabaseRestClient db,
                                           FastlaneMetadataService metadata)
    {
        if (!db.IsConfigured(luma: true))
            return Error(500, "Database connection failed");
        try
        {
            var app = First(await Get(
                db, "store_apps",
                Query(("select", "*,category:store_categories(*)," +
                                     "platforms:store_app_platforms(*)"),
                      ("id", "eq." + id), ("limit", "1")),
                context.RequestAborted));
            if (app is null)
                return Error(404, "App not found");
            var apps = await NormalizeApps(
                db, metadata, new JsonArray(Copy(app)),
                context.Request.Query["platform"].ToString(),
                context.RequestAborted);
            return Results.Json(apps.FirstOrDefault());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(404, "App not found", ex.Message);
        }
    }

    private static async Task<IResult> Developer(string id, HttpContext context,
                                                 SupabaseRestClient db)
    {
        if (!db.IsConfigured(luma: true))
            return Error(500, "Database connection failed");
        try
        {
            var ct = context.RequestAborted;
            var profile = First(await Get(
                db, "luma_developer_profiles",
                Query(
                    ("select", "developer_id,display_name,bio,website_url," +
                                   "github_url,gitlab_url,avatar_url,verified"),
                    ("developer_id", "eq." + id), ("limit", "1")),
                ct));
            var apps = Rows(await Get(
                db, "store_apps",
                Query(("select",
                       "id,package_name,name,icon_url,short_" +
                           "description,developer_name,version,updated_at"),
                      ("developer_id", "eq." + id), ("archived_at", "is.null"),
                      ("order", "updated_at.desc")),
                ct));
            if (profile is null && apps.Count == 0)
                return Error(404, "Developer not found");
            var funding = First(await Get(
                db, "luma_developer_funding",
                Query(("select", "donate_url,liberapay,opencollective," +
                                     "bitcoin,litecoin,crypto_addresses"),
                      ("developer_id", "eq." + id), ("limit", "1")),
                ct));
            JsonObject? fundingResult = null;
            if (funding is not null)
            {
                var crypto =
                    funding["crypto_addresses"]?.DeepClone() as JsonObject ??
                    new JsonObject();
                foreach (var (field, key)
                             in new[] { ("bitcoin", "bitcoin::Bitcoin"),
                                        ("litecoin", "litecoin::Litecoin") })
                    if (Text(funding, field).Length > 0 &&
                        Text(crypto, key).Length == 0)
                        crypto[key] = Copy(funding[field]);
                fundingResult = new JsonObject {
                    ["donate_url"] = Nonempty(funding["donate_url"]),
                    ["liberapay"] = Nonempty(funding["liberapay"]),
                    ["opencollective"] = Nonempty(funding["opencollective"]),
                    ["crypto_addresses"] = crypto
                };
            }
            var name = Text(profile, "display_name");
            if (name.Length == 0)
                name = Text(apps.FirstOrDefault(), "developer_name");
            var result =
                new JsonObject { ["developer_id"] = id,
                                 ["display_name"] =
                                     name.Length == 0 ? "Developer" : name,
                                 ["verified"] =
                                     profile?["verified"]?.ToString().Equals(
                                         "true",
                                         StringComparison.OrdinalIgnoreCase) ==
                                     true,
                                 ["funding"] = fundingResult, ["apps"] = apps };
            foreach (var field in new[] { "bio", "website_url", "github_url",
                                          "gitlab_url", "avatar_url" })
                result[field] = Nonempty(profile?[field]);
            return Results.Json(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(500, "Failed to fetch developer", ex.Message);
        }
    }

    private static async Task<IResult> Ratings(string id, HttpContext context,
                                               SupabaseRestClient db)
    {
        try
        {
            var app = await ResolveApp(db, id, context.RequestAborted);
            var ratings =
                Rows(await Get(db, "store_app_ratings",
                               Query(("select", "rating"),
                                     ("app_id", "eq." + Text(app, "id"))),
                               context.RequestAborted))
                    .Select(r => Number(r?["rating"]))
                    .ToArray();
            return Results.Json(
                new { app_id = Text(app, "id"),
                      average = ratings.Length == 0 ? 0 : ratings.Average(),
                      count = ratings.Length });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(404, "Ratings not found", ex.Message);
        }
    }

    private static async Task<IResult> Reviews(string id, HttpContext context,
                                               SupabaseRestClient db)
    {
        try
        {
            var app = await ResolveApp(db, id, context.RequestAborted);
            var sort =
                context.Request.Query["sort"].ToString().ToLowerInvariant();
            var rows = Rows(await Get(
                db, "store_app_ratings",
                Query(("select", "rating,review_text,updated_at"),
                      ("app_id", "eq." + Text(app, "id")),
                      ("review_text", "not.is.null"),
                      ("order", sort == "highest"  ? "rating.desc"
                                : sort == "oldest" ? "updated_at.asc"
                                                   : "updated_at.desc"),
                      ("limit", "100")),
                context.RequestAborted));
            var reviews = new JsonArray();
            foreach (var row in rows.OfType<JsonObject>())
            {
                if (row["review_text"] is not JsonValue value ||
                    !value.TryGetValue<string>(out var review) ||
                    string.IsNullOrWhiteSpace(review))
                    continue;
                reviews.Add(new JsonObject { ["rating"] = Number(row["rating"]),
                                             ["review_text"] = review.Trim(),
                                             ["updated_at"] =
                                                 Copy(row["updated_at"]) });
            }
            return Results.Json(reviews);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(404, "Reviews not found", ex.Message);
        }
    }

    private static async Task<IResult> Personal(HttpContext context,
                                                SupabaseRestClient db,
                                                string kind, string? id = null)
    {
        var put = HttpMethods.IsPut(context.Request.Method);
        var delete = HttpMethods.IsDelete(context.Request.Method);
        var rating = kind == "rating";
        try
        {
            double score = 0;
            string review = "";
            if (put && rating)
            {
                JsonNode? body;
                try
                {
                    body = await JsonNode.ParseAsync(
                        context.Request.Body,
                        cancellationToken: context.RequestAborted);
                }
                catch (JsonException)
                {
                    return Error(400, "Invalid rating",
                                 "rating must be an integer from 1 to 5");
                }
                var raw = (body as JsonObject)?["rating"];
                if (raw is null ||
                    !double.TryParse(raw.ToString(), NumberStyles.Float,
                                     CultureInfo.InvariantCulture, out score) ||
                    !double.IsFinite(score) || score != Math.Truncate(score) ||
                    score < 1 || score > 5)
                    return Error(400, "Invalid rating",
                                 "rating must be an integer from 1 to 5");
                if ((body as JsonObject)?["review_text"] is JsonValue value &&
                    value.TryGetValue<string>(out var text))
                    review = text.Trim();
                if (review.Length > 2000)
                    return Error(
                        400, "Review too long",
                        "review_text must be 2000 characters or fewer");
            }
            var (user, token) = await db.AuthenticateAsync(context, luma: true);
            var userId = Text(user, "id");
            if (userId.Length == 0)
                throw new ApiException(401, "Authentication required");
            var ct = context.RequestAborted;
            var table = kind is "favorite" or "favorites"
                            ? "store_saved_apps"
                            : "store_app_ratings";
            if (id is null)
            {
                var select =
                    kind == "favorites"
                        ? "app_id,created_at,app:store_apps(id," +
                              "package_name,name,icon_url)"
                        : "app_id,rating,review_text,updated_at,app:" +
                              "store_apps(id,package_name,name,icon_url)";
                return Results.Json(Rows(await Get(
                    db, table,
                    Query(("select", select), ("user_id", "eq." + userId),
                          ("order", kind == "favorites" ? "created_at.desc"
                                                        : "updated_at.desc")),
                    ct, token)));
            }
            var app = await ResolveApp(db, id, ct, token);
            var appId = Text(app, "id");
            var fields =
                rating ? "rating,review_text,updated_at" : "app_id,created_at";
            var q =
                Query(("app_id", "eq." + appId), ("user_id", "eq." + userId));
            if (delete)
            {
                await db.SendAsync(HttpMethod.Delete, "/rest/v1/" + table, q,
                                   luma: true, token: token,
                                   cancellationToken: ct);
                return Results.NoContent();
            }
            JsonObject? row;
            if (put)
            {
                if (rating && Text(app, "developer_id") == userId)
                    return Error(403, "Developers cannot rate their own app");
                var body =
                    new JsonObject { ["app_id"] = appId, ["user_id"] = userId };
                if (rating)
                {
                    body["rating"] = (int)score;
                    body["review_text"] =
                        review.Length == 0 ? null : JsonValue.Create(review);
                    body["updated_at"] = DateTimeOffset.UtcNow.ToString(
                        "O", CultureInfo.InvariantCulture);
                }
                row = First(await db.SendAsync(
                          HttpMethod.Post, "/rest/v1/" + table,
                          Query(("on_conflict", "app_id,user_id"),
                                ("select", fields)),
                          body, luma: true, token: token,
                          prefer: ("resolution=merge-duplicates,return=" +
                                   "representation"),
                          cancellationToken: ct)) ??
                      throw new ApiException(502,
                                             "Database returned no saved row");
            }
            else
            {
                q.Add(new("select", fields));
                q.Add(new("limit", "1"));
                row = First(await Get(db, table, q, ct, token));
            }
            var result = new JsonObject { ["app_id"] = appId };
            if (rating)
                foreach (var field in new[] { "rating", "review_text",
                                              "updated_at" })
                    result[field] = Copy(row?[field]);
            else
            {
                if (put)
                    result["created_at"] = Copy(row?["created_at"]);
                result["favorite"] = put || row is not null;
            }
            return Results.Json(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var status = Status(ex, 500);
            var error = put      ? rating ? "Unable to save rating"
                                          : "Unable to save favorite"
                        : delete ? rating ? "Unable to delete rating"
                                          : "Unable to remove favorite"
                                 : "Authentication required";
            if (rating && status == 403)
                error = put ? ex.Message : "Google sign-in required";
            return Error(status, error, ex.Message);
        }
    }

    private static bool ValidHttps(Uri uri) => uri.Scheme == Uri.UriSchemeHttps
                                               && uri.IsDefaultPort
                                               && uri.UserInfo.Length == 0;

    private static async Task<JsonObject> Release(IHttpClientFactory factory,
                                                  string url, string? token,
                                                  CancellationToken ct)
    {
        var uri = new Uri(url);
        if (!ValidHttps(uri) ||
            uri.Host is not("api.github.com" or "gitlab.com" or
                            "codeberg.org"))
            throw new ApiException(400, "Unsupported release API host");
        using var client = factory.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("Luma-Store-All-API");
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
        // HttpClient strips Authorization on automatic redirects; never attach provider credentials to another host.
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new ApiException((int)response.StatusCode,
                                   "Unable to resolve release source");
        await using var stream =
            await response.Content.ReadAsStreamAsync(timeout.Token);
        return await JsonNode.ParseAsync(
                   stream, cancellationToken: timeout.Token) as JsonObject ??
               throw new ApiException(400, "Invalid release response");
    }

    private static async Task<IResult> ResolveSource(HttpContext context,
                                                     IHttpClientFactory factory)
    {
        try
        {
            var sourceUrl = context.Request.Query["url"].ToString().Trim();
            if (sourceUrl.Length == 0)
                return Error(400, "url is required");
            if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) ||
                !ValidHttps(uri))
                return Error(400, "Unable to resolve source",
                             "Source URL must use HTTPS without credentials " +
                                 "or a custom port");
            var parts = uri.AbsolutePath
                            .Split('/', StringSplitOptions.RemoveEmptyEntries)
                            .Select(Uri.UnescapeDataString)
                            .ToArray();
            var provider = parts.Length >= 2
                               ? uri.Host switch { "github.com" => "github",
                                                   "gitlab.com" => "gitlab",
                                                   "codeberg.org" => "codeberg",
                                                   _ => "direct" }
                               : "direct";
            var suppliedProvider = context.Request.Headers["x-vcs-provider"]
                                       .ToString()
                                       .ToLowerInvariant();
            var authorization =
                context.Request.Headers.Authorization.ToString();
            var token = provider != "direct" &&
                                (suppliedProvider == provider ||
                                 suppliedProvider == "custom:codeberg" &&
                                     provider == "codeberg") &&
                                authorization.StartsWith(
                                    "Bearer ", StringComparison.Ordinal)
                            ? authorization[7..].Trim()
                            : null;
            JsonNode? version = null, title = null, published = null;
            var assets = new JsonArray();
            if (provider == "direct")
            {
                var name = parts.LastOrDefault() ?? "Download";
                AddAsset(assets, name, uri.AbsoluteUri, null);
            }
            else
            {
                var owner = Uri.EscapeDataString(parts[0]);
                var repo = Uri.EscapeDataString(Regex.Replace(
                    parts[1], @"\.git$", "", RegexOptions.IgnoreCase));
                var project = Uri.EscapeDataString(
                    Regex.Replace(string.Join("/", parts), @"\.git$", "",
                                  RegexOptions.IgnoreCase));
                var url = provider switch {
                    "github" =>
                        $"https://api.github.com/repos/{owner}/{repo}/releases/latest",
                    "gitlab" =>
                        $"https://gitlab.com/api/v4/projects/{project}/releases/permalink/latest",
                    _ =>
                        $"https://codeberg.org/api/v1/repos/{owner}/{repo}/releases/latest"
                };
                var release =
                    await Release(factory, url, token, context.RequestAborted);
                version =
                    Nonempty(release["tag_name"]) ?? Nonempty(release["name"]);
                title = Nonempty(release["name"]) ?? Copy(version);
                published =
                    Nonempty(release[provider == "gitlab" ? "released_at"
                                                          : "published_at"]);
                if (provider != "github")
                    published ??= Nonempty(release["created_at"]);
                var rows =
                    provider == "gitlab"
                        ? Rows((release["assets"] as JsonObject)?["links"])
                        : Rows(release["assets"]);
                foreach (var asset in rows.OfType<JsonObject>())
                {
                    var name = Text(asset, "name");
                    var download = Text(asset, "browser_download_url");
                    JsonNode? size =
                        Number(asset["size"]) == 0 ? null : Copy(asset["size"]);
                    if (provider == "gitlab")
                    {
                        if (name.Length == 0)
                            name = Text(asset, "url");
                        download = Text(asset, "direct_asset_url");
                        if (download.Length == 0)
                            download = Text(asset, "url");
                        size = null;
                    }
                    AddAsset(assets, name, download, size);
                }
            }
            var platform = context.Request.Query["platform"].ToString().Trim();
            if (platform.Length > 0 &&
                !platform.Equals("android", StringComparison.OrdinalIgnoreCase))
                assets = new JsonArray();
            return Results.Json(new JsonObject { ["source_url"] = sourceUrl,
                                                 ["provider"] = provider,
                                                 ["version"] = version,
                                                 ["title"] = title,
                                                 ["published_at"] = published,
                                                 ["assets"] = assets });
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException ||
                  !context.RequestAborted.IsCancellationRequested)
        {
            return Error(Status(ex, 400) == 404 ? 404 : 400,
                         "Unable to resolve source", ex.Message);
        }
    }

    private static void AddAsset(JsonArray assets, string name, string download,
                                 JsonNode? size)
    {
        if (!name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            return;
        if (!Uri.TryCreate(download, UriKind.Absolute, out var uri) ||
            !ValidHttps(uri))
            return;
        assets.Add(
            new JsonObject { ["name"] = name, ["download_url"] = download,
                             ["size"] = size, ["platform"] = "Android" });
    }
}
