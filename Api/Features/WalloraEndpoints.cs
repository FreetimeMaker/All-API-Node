using System.Text.Json.Nodes;
using AllApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AllApi.Features;

public static class WalloraEndpoints
{
    public static void MapWalloraEndpoints(this IEndpointRouteBuilder endpoints)
    {
        foreach (var version in new[] { "v1", "v2" })
        {
            var group = endpoints.MapGroup($"/{version}/wallora/wallpapers");
            group.MapGet("/", List);
            group.MapGet("/{id}", Details);
            group.MapPost("/", Save);
            group.MapPost("/{id}/purchase", Purchase);
        }
    }

    private static List<KeyValuePair<string, string?>> Query(string? id = null)
    {
        var query =
            new List<KeyValuePair<string, string?>> { new("select", "*") };
        if (id is not null)
            query.Add(new("id", "eq." + id));
        return query;
    }

    private static JsonObject Adjust(JsonObject wallpaper, HttpRequest request)
    {
        var result = (JsonObject)wallpaper.DeepClone();
        var image = JsonTools.Text(wallpaper, "image_url");
        if (image.Length > 0 &&
            !image.StartsWith("http", StringComparison.Ordinal))
            result["image_url"] = $"{request.Scheme}://{request.Host}{image}";
        var android = request.Headers.UserAgent.ToString().Contains(
                          "android", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(request.Headers["x-platform"], "android",
                                    StringComparison.OrdinalIgnoreCase);
        var app = request.Headers["x-app-id"].ToString();
        if (app.Length == 0)
            app = request.Headers["x-requested-with"].ToString();
        if (android && app == "com.freetime.wallora")
        {
            result["original_cost"] = wallpaper["cost"]?.DeepClone();
            result["cost"] = 0;
        }
        return result;
    }

    private static async Task<IResult> List(HttpContext context,
                                            SupabaseRestClient client)
    {
        if (!client.IsConfigured())
            return Results.Json(
                new { error = "Database connection not available" },
                statusCode: 503);
        try
        {
            var query = Query();
            var category = context.Request.Query["category"].ToString();
            if (category.Length > 0)
                query.Add(new("category", "eq." + category));
            var data = await client.SendAsync(
                HttpMethod.Get, "/rest/v1/wallora_wallpapers", query,
                cancellationToken: context.RequestAborted);
            var result = new JsonArray();
            foreach (var item in JsonTools.Array(data).OfType<JsonObject>())
                result.Add(Adjust(item, context.Request));
            return Results.Json(result);
        }
        catch (ApiException)
        {
            return Results.Json(new { error = "Failed to fetch wallpapers",
                                      details = "Unable to load wallpapers" },
                                statusCode: 500);
        }
    }

    private static async Task<JsonObject?> Find(SupabaseRestClient client,
                                                string id, CancellationToken ct,
                                                string? token = null)
    {
        var data = JsonTools.Array(await client.SendAsync(
            HttpMethod.Get, "/rest/v1/wallora_wallpapers", Query(id),
            token: token, cancellationToken: ct));
        return data.Count == 1 ? data[0] as JsonObject : null;
    }

    private static async Task<IResult> Details(string id, HttpContext context,
                                               SupabaseRestClient client)
    {
        if (!client.IsConfigured())
            return Results.Json(
                new { error = "Database connection not available" },
                statusCode: 503);
        try
        {
            var wallpaper = await Find(client, id, context.RequestAborted);
            return wallpaper is null
                       ? Results.Json(new { error = "Wallpaper not found" },
                                      statusCode: 404)
                       : Results.Json(Adjust(wallpaper, context.Request));
        }
        catch (ApiException)
        {
            return Results.Json(new { error = "Wallpaper not found" },
                                statusCode: 404);
        }
    }

    private static async Task<IResult> Save(HttpContext context,
                                            SupabaseRestClient client)
    {
        try
        {
            var (user, token) = await client.AuthenticateAsync(context);
            if (!client.IsConfigured())
                return Results.Json(new { error = "Cloud storage unavailable" },
                                    statusCode: 503);
            var body = await context.Request.ReadFromJsonAsync<JsonObject>(
                           context.RequestAborted) ??
                       new JsonObject();
            body["created_by"] = user["id"]?.DeepClone();
            var data = await client.SendAsync(
                HttpMethod.Post, "/rest/v1/wallora_wallpapers", Query(), body,
                token: token,
                prefer: "resolution=merge-duplicates,return=representation",
                cancellationToken: context.RequestAborted);
            return Results.Json(data, statusCode: 201);
        }
        catch (ApiException ex)
        {
            var unauthorized = ex.StatusCode is 401 or 403;
            return Results.Json(
                new { error = "Failed to save wallpaper",
                      details = unauthorized ? "Authorization failed"
                                             : "Unable to save wallpaper" },
                statusCode: unauthorized ? ex.StatusCode : 400);
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.Json(new { error = "Failed to save wallpaper",
                                      details = "Invalid JSON body" },
                                statusCode: 400);
        }
    }

    private static async Task<IResult> Purchase(string id, HttpContext context,
                                                SupabaseRestClient client)
    {
        try
        {
            var (user, token) = await client.AuthenticateAsync(context);
            if (!client.IsConfigured())
                return Results.Json(new { error = "Cloud storage unavailable" },
                                    statusCode: 503);
            JsonObject? wallpaper;
            try
            {
                wallpaper =
                    await Find(client, id, context.RequestAborted, token);
            }
            catch (ApiException)
            {
                wallpaper = null;
            }
            if (wallpaper is null)
                return Results.Json(new { error = "Wallpaper not found" },
                                    statusCode: 404);
            var adjusted = Adjust(wallpaper, context.Request);
            JsonNode? data;
            try
            {
                data = await client.SendAsync(
                    HttpMethod.Post, "/rest/v1/wallora_purchases", Query(),
                    new JsonObject { ["user_id"] = user["id"]?.DeepClone(),
                                     ["wallpaper_id"] = id },
                    token: token, prefer: "return=representation",
                    cancellationToken: context.RequestAborted);
            }
            catch (ApiException ex) when (ex.Code == "23505")
            {
                return Results.Json(
                    new { error = "Wallpaper already purchased" },
                    statusCode: 400);
            }
            var free =
                adjusted["cost"] is JsonValue value &&
                value.GetValueKind() == System.Text.Json.JsonValueKind.Number &&
                double.TryParse(
                    value.ToJsonString(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var cost) &&
                cost == 0;
            return Results.Json(
                new { message = free ? "Wallpaper added to library"
                                     : "Purchase successful",
                      cost = adjusted["cost"]?.DeepClone(), data },
                statusCode: 201);
        }
        catch (ApiException ex)
        {
            var unauthorized = ex.StatusCode is 401 or 403;
            return Results.Json(
                new { error = "Purchase failed",
                      details = unauthorized ? "Authorization failed"
                                             : "Unable to purchase wallpaper" },
                statusCode: unauthorized ? ex.StatusCode : 500);
        }
    }
}
