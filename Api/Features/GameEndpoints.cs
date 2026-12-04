using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllApi.Infrastructure;

namespace AllApi.Features;

public static class GameEndpoints
{
    private const string Columns =
        "id,developer_id,title,description,instructions,category,platform," +
        "play_url,download_url,cover_url,source_url,status,created_at," +
        "updated_at";
    private static readonly HashSet<string> Categories =
        ["arcade", "puzzle", "action", "strategy", "sports", "other"];
    private static readonly HashSet<string> Platforms =
        ["browser", "mobile", "desktop"];
    private static readonly HashSet<string> Editable = [
        "id", "title", "description", "instructions", "category", "platform",
        "play_url", "download_url", "cover_url", "source_url", "status"
    ];

    public static void MapGameEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var games = endpoints.MapGroup("/v2/lumastore/games");
        games.MapGet("", List);
        games.MapGet("/{id}", Details);
        games.MapPost("", Save);
    }

    private static bool GameId(string? id) =>
        id is not null
        && Regex.IsMatch(id, @"\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z",
                         RegexOptions.IgnoreCase |
                             RegexOptions.CultureInvariant);
    private static IResult Error(int status, string error) =>
        Results.Json(new { error }, statusCode: status);
    private static string Literal(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static async Task<IResult> List(HttpContext context,
                                            SupabaseRestClient database)
    {
        context.Response.Headers.CacheControl = "no-store";
        var query = context.Request.Query;
        var id = query["id"].ToString();
        var platform = query["platform"].ToString();
        var category = query["category"].ToString();
        var search = query["search"].ToString().Trim();
        if (query.ContainsKey("id") && !GameId(id))
            return Error(400, "Invalid game id.");
        if (query.ContainsKey("platform") && !Platforms.Contains(platform))
            return Error(400, "Invalid game platform.");
        if (query.ContainsKey("category") && !Categories.Contains(category))
            return Error(400, "Invalid game category.");
        if (search.EnumerateRunes().Count() > 200 || search.Any(char.IsControl))
            return Error(400, "Invalid game search.");
        var limit = 100;
        var offset = 0;
        if (query.ContainsKey("limit") &&
            (!int.TryParse(query["limit"], NumberStyles.None,
                           CultureInfo.InvariantCulture, out limit) ||
             limit is < 1 or > 100))
            return Error(400, "Limit must be between 1 and 100.");
        if (query.ContainsKey("offset") &&
            (!int.TryParse(query["offset"], NumberStyles.None,
                           CultureInfo.InvariantCulture, out offset) ||
             offset < 0))
            return Error(400, "Offset must be a nonnegative integer.");
        if (!database.IsConfigured(luma: true))
            return Error(503, "Game catalog is not configured.");
        var filters =
            new Dictionary<string,
                           string?> { ["select"] = Columns,
                                      ["status"] = "eq.published",
                                      ["order"] = "created_at.desc,id.asc",
                                      ["limit"] = limit.ToString(
                                          CultureInfo.InvariantCulture),
                                      ["offset"] = offset.ToString(
                                          CultureInfo.InvariantCulture) };
        if (id.Length > 0)
            filters["id"] = "eq." + id;
        if (platform.Length > 0)
            filters["platform"] = "eq." + platform;
        if (category.Length > 0)
            filters["category"] = "eq." + category;
        if (search.Length > 0)
        {
            // Quote the entire PostgREST filter value, so commas/parentheses cannot add conditions.
            var pattern = Literal("%" +
                                  search.Replace("\\", "\\\\")
                                      .Replace("%", "\\%")
                                      .Replace("_", "\\_") +
                                  "%");
            filters["or"] =
                $"(title.ilike.{pattern},description.ilike.{pattern})";
        }
        try
        {
            var rows =
                await database.SendAsync(
                    HttpMethod.Get, "/rest/v1/games", filters, luma: true,
                    cancellationToken: context.RequestAborted) as JsonArray ??
                throw new InvalidOperationException("Expected game rows");
            return Results.Json(new { games = rows });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Error(500, "Unable to load games.");
        }
    }

    private static async Task<IResult> Details(string id, HttpContext context,
                                               SupabaseRestClient database)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!GameId(id))
            return Error(400, "Invalid game id.");
        if (!database.IsConfigured(luma: true))
            return Error(503, "Game catalog is not configured.");
        try
        {
            var rows =
                await database.SendAsync(
                    HttpMethod.Get, "/rest/v1/games",
                    new Dictionary<string, string?> { ["select"] = Columns,
                                                      ["id"] = "eq." + id,
                                                      ["status"] =
                                                          "eq.published",
                                                      ["limit"] = "1" },
                    luma: true, cancellationToken: context.RequestAborted)
                    as JsonArray ??
                throw new InvalidOperationException("Expected game rows");
            return rows.Count == 1 ? Results.Json(new { game = rows[0] })
                                   : Error(404, "Game not found.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Error(500, "Unable to load game.");
        }
    }

    private static async Task<IResult> Save(HttpContext context,
                                            SupabaseRestClient database)
    {
        context.Response.Headers.CacheControl = "no-store";
        JsonObject user;
        try
        {
            (user, _) = await database.AuthenticateAsync(context, luma: true);
        }
        catch (ApiException)
        {
            return Error(401, "Invalid or expired session.");
        }
        if (!database.IsConfigured(luma: true, service: true))
            return Error(503, "Game publishing is not configured.");
        JsonNode? input;
        try
        {
            input = await JsonNode.ParseAsync(
                context.Request.Body,
                cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Error(400, "Invalid JSON.");
        }
        var (data, errors) = ValidateInput(
            input, $"{context.Request.Scheme}://{context.Request.Host}");
        if (data is null)
            return Results.Json(new { error = "Invalid game input.", errors },
                                statusCode: 400);
        var id = JsonTools.Text(data, "id");
        data.Remove("id");
        var owner = JsonTools.Text(user, "id");
        var filters = new Dictionary<string, string?> { ["select"] = Columns };
        if (id.Length > 0)
        {
            filters["id"] = "eq." + id;
            filters["developer_id"] = "eq." + owner;
        }
        else
            data["developer_id"] = owner;
        try
        {
            // The website schema grants the newer platform fields only to trusted backends.
            // Authenticate first, whitelist fields, and scope updates to the verified owner.
            var rows =
                await database.SendAsync(
                    id.Length > 0 ? HttpMethod.Patch : HttpMethod.Post,
                    "/rest/v1/games", filters, data, luma: true, service: true,
                    prefer: "return=representation",
                    cancellationToken: context.RequestAborted) as JsonArray ??
                throw new InvalidOperationException("Expected saved game rows");
            if (rows.Count == 0)
                return Error(404, "Game not found.");
            if (rows.Count != 1)
                throw new InvalidOperationException("Ambiguous game write");
            return Results.Json(new { game = rows[0] },
                                statusCode: id.Length > 0 ? 200 : 201);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Error(500, "Unable to save game.");
        }
    }

    // Matches the website's full-replacement input contract, not a partial PATCH.
    public static (JsonObject? Data, JsonObject Errors)
        ValidateInput(JsonNode? input, string requestOrigin)
    {
        var errors = new JsonObject();
        if (input is not JsonObject raw)
            return (null,
                    new JsonObject { ["input"] = "Expected a game object." });
        foreach (var pair in raw)
            if (!Editable.Contains(pair.Key))
                errors[pair.Key] = "Unknown or read-only field.";
        if (raw.ContainsKey("id") && !GameId(String(raw["id"])))
            errors["id"] = "Expected a UUID.";
        string Text(string key, int max)
        {
            var text = String(raw[key])?.Trim() ?? "";
            if (text.Length == 0 || text.EnumerateRunes().Count() > max ||
                text.Contains('\0'))
                errors[key] = $"Required; maximum {max} characters.";
            return text;
        }
        var title = Text("title", 120);
        var description = Text("description", 5000);
        var instructions = Text("instructions", 5000);
        var category = String(raw["category"]);
        var status = String(raw["status"]);
        var platform =
            raw.ContainsKey("platform") ? String(raw["platform"]) : "browser";
        if (category is null || !Categories.Contains(category))
            errors["category"] = "Invalid category.";
        if (status is not("draft" or "published"))
            errors["status"] = "Expected draft or published.";
        if (platform is null || !Platforms.Contains(platform))
            errors["platform"] = "Invalid platform.";
        string ? Url(string key)
        {
            if (!raw.ContainsKey(key) || raw[key] is null ||
                String(raw[key]) == "")
                return null;
            var url = ValidateUrl(String(raw[key]), requestOrigin);
            if (url is null)
                errors[key] = "Expected a public HTTPS URL or null.";
            return url;
        }
        var play = Url("play_url");
        var download = Url("download_url");
        if (platform == "browser")
        {
            if (play is null)
                errors["play_url"] = "A public HTTPS play URL is required.";
            if (download is not null)
                errors["download_url"] = "Browser games use a play URL only.";
        }
        else if (platform is "mobile" or "desktop")
        {
            if (play is not null)
                errors["play_url"] = "Native games use a download URL only.";
            if (status == "published" && download is null)
                errors["download_url"] =
                    "A public HTTPS download URL is required to publish.";
        }
        var cover = Url("cover_url");
        var source = Url("source_url");
        if (errors.Count > 0)
            return (null, errors);
        var data = new JsonObject { ["title"] = title,
                                    ["description"] = description,
                                    ["instructions"] = instructions,
                                    ["category"] = category,
                                    ["platform"] = platform,
                                    ["status"] = status,
                                    ["play_url"] = play,
                                    ["download_url"] = download,
                                    ["cover_url"] = cover,
                                    ["source_url"] = source };
        if (raw.ContainsKey("id"))
            data["id"] = String(raw["id"]);
        return (data, errors);
    }

    private static string? String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    // A syntactic public-host check only. These game URLs are never fetched by the API.
    public static string? ValidateUrl(string? value, string requestOrigin)
    {
        if (value is null || value.Length > 2048 ||
            !value.StartsWith("https://", StringComparison.Ordinal) ||
            value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) ||
                           c == '\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.UserInfo.Length > 0 || uri.Port != 443)
            return null;
        var host = uri.IdnHost.ToLowerInvariant();
        var labels = host.Split('.');
        if (host.Length > 253 || labels.Length < 2 ||
            IPAddress.TryParse(host, out _) ||
            labels.Any(label => !Regex.IsMatch(
                           label, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z",
                           RegexOptions.CultureInvariant)) ||
            !Regex.IsMatch(labels[^1], @"\A[a-z]{2,63}\z",
                           RegexOptions.CultureInvariant) ||
            Regex.IsMatch(host,
                          @"(?:\A|\.)(localhost|local|internal|intranet|lan|" +
                              @"home|test|invalid|example|onion|arpa)\z") ||
            Regex.IsMatch(host,
                          @"(?:\A|\.)(example\.(com|net|org)|" +
                              @"localtest\.me|lvh\.me|nip\.io|sslip\.io)\z"))
            return null;
        if (Uri.TryCreate(requestOrigin, UriKind.Absolute, out var origin) &&
            uri.Scheme == origin.Scheme &&
            uri.IdnHost.Equals(origin.IdnHost,
                               StringComparison.OrdinalIgnoreCase) &&
            uri.Port == origin.Port)
            return null;
        return uri.AbsoluteUri;
    }
}
