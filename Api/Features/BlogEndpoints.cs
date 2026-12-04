using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AllApi.Features;

public static class BlogEndpoints
{
    private const string GithubApi =
        "https://api.github.com/repos/FreetimeMaker/MD-Blog/contents/public/" +
        "blogs";
    private const string RawBase = "https://raw.githubusercontent.com/" +
                                   "FreetimeMaker/MD-Blog/main/public/blogs";

    public static void MapBlogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v2/blog");
        group.MapGet("/posts", Posts);
        group.MapGet("/posts/{slug}", Details);
        group.MapGet("/categories", Categories);
    }

    private static async Task<string?> Get(IHttpClientFactory factory,
                                           string url, CancellationToken ct,
                                           bool missingAllowed = false)
    {
        using var client = factory.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("All-API-Node");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, timeout.Token);
        if (missingAllowed && response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static Task<string?> Load(IHttpClientFactory factory, string slug,
                                      CancellationToken ct) =>
        Regex.IsMatch(slug, @"\A[a-zA-Z0-9._-]+\z")
            ? Get(factory, $"{RawBase}/{Uri.EscapeDataString(slug)}.md", ct,
                  true)
            : Task.FromResult<string?>(null);

    private static JsonObject Parse(string slug, string markdown)
    {
        var titleMatch =
            Regex.Match(markdown, @"^# (.+)$", RegexOptions.Multiline);
        var fallback = slug.Replace('-', ' ');
        fallback =
            Regex.Replace(fallback, @"^\w", m => m.Value.ToUpperInvariant(),
                          RegexOptions.ECMAScript);
        var timestampMatch = Regex.Match(
            markdown, @"Released on[\s\S]*?<t:(\d+)(?::[tTdDfFR])?>",
            RegexOptions.IgnoreCase);
        long timestamp = 0;
        if (timestampMatch.Success)
            long.TryParse(timestampMatch.Groups[1].Value, out timestamp);
        else
        {
            var date =
                Regex.Match(markdown,
                            @"Released " + @"on\s+(\d{2})\.(\d{2})\.(\d{4})(?" +
                                           @":\s+at)?\s+(\d{2}):(\d{2})",
                            RegexOptions.IgnoreCase);
            if (date.Success &&
                DateTimeOffset.TryParseExact(
                    $"{date.Groups[3].Value}-{date.Groups[2].Value}-{date.Groups[1].Value}T{date.Groups[4].Value}:{date.Groups[5].Value}:00Z",
                    "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var release))
                timestamp = release.ToUnixTimeSeconds();
        }
        var categoryMatch = Regex.Match(markdown, @"Categories:\s*(.+)",
                                        RegexOptions.IgnoreCase);
        var categories = new JsonArray();
        if (categoryMatch.Success)
            foreach (var category in categoryMatch.Groups[1]
                         .Value.Split(',')
                         .Select(x => x.Replace("*", "").Trim())
                         .Where(x => x.Length > 0))
                categories.Add(category);
        return new JsonObject { ["slug"] = slug,
                                ["title"] = titleMatch.Success
                                                ? titleMatch.Groups[1].Value
                                                : fallback,
                                ["releaseTimestamp"] = timestamp,
                                ["categories"] = categories };
    }

    private static async Task<JsonObject[]> LoadPosts(
        IHttpClientFactory factory, CancellationToken ct)
    {
        var files =
            JsonNode.Parse(await Get(factory, GithubApi, ct) ?? "[]")
                as JsonArray ??
            throw new InvalidOperationException("Invalid GitHub response");
        var tasks =
            files.OfType<JsonObject>()
                .Where(file => JsonTools.Text(file, "type") == "file" &&
                               JsonTools.Text(file, "name")
                                   .EndsWith(".md", StringComparison.Ordinal))
                .Select(async file =>
                        {
                            var slug = JsonTools.Text(file, "name")[..^ 3];
                            var markdown = await Load(factory, slug, ct);
                            return markdown is null ? null
                                                    : Parse(slug, markdown);
                        });
        return (await Task.WhenAll(tasks)).OfType<JsonObject>().ToArray();
    }

    private static void Cache(HttpContext context) =>
        context.Response.Headers.CacheControl =
            "public, max-age=60, s-maxage=300";

    private static async Task<IResult> Posts(HttpContext context,
                                             IHttpClientFactory factory)
    {
        try
        {
            var posts = await LoadPosts(factory, context.RequestAborted);
            var filters = context.Request.Query["category"]
                              .ToString()
                              .Split(',')
                              .Select(x => x.Trim())
                              .Where(x => x.Length > 0)
                              .ToArray();
            var result =
                posts
                    .Where(
                        post => filters.All(
                            filter => JsonTools.Array(post["categories"])
                                          .Any(category => string.Equals(
                                                   category?.GetValue<string>(),
                                                   filter,
                                                   StringComparison
                                                       .OrdinalIgnoreCase))))
                    .OrderByDescending(
                        post => post["releaseTimestamp"]!.GetValue<long>())
                    .ToArray();
            Cache(context);
            return Results.Json(new { posts = result });
        }
        catch (Exception ex) when (
            ex is HttpRequestException or OperationCanceledException or
                System.Text.Json.JsonException or InvalidOperationException)
        {
            return Results.Json(new { error = "Could not load blog posts" },
                                statusCode: 502);
        }
    }

    private static async Task<IResult> Details(string slug, HttpContext context,
                                               IHttpClientFactory factory)
    {
        try
        {
            var markdown = await Load(factory, slug, context.RequestAborted);
            if (markdown is null)
                return Results.Json(new { error = "Post not found" },
                                    statusCode: 404);
            var post = Parse(slug, markdown);
            post["markdown"] = markdown;
            Cache(context);
            return Results.Json(post);
        }
        catch (Exception ex) when (
            ex is HttpRequestException or OperationCanceledException or
                System.Text.Json.JsonException or InvalidOperationException)
        {
            return Results.Json(new { error = "Could not load blog post" },
                                statusCode: 502);
        }
    }

    private static async Task<IResult> Categories(HttpContext context,
                                                  IHttpClientFactory factory)
    {
        try
        {
            var posts = await LoadPosts(factory, context.RequestAborted);
            var categories =
                posts
                    .SelectMany(post => JsonTools.Array(post["categories"])
                                            .Select(x => x!.GetValue<string>()))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(x => x,
                             StringComparer.Create(
                                 CultureInfo.GetCultureInfo("en-US"), false))
                    .ToArray();
            Cache(context);
            return Results.Json(new { categories });
        }
        catch (Exception ex) when (
            ex is HttpRequestException or OperationCanceledException or
                System.Text.Json.JsonException or InvalidOperationException)
        {
            return Results.Json(
                new { error = "Could not load blog categories" },
                statusCode: 502);
        }
    }
}
