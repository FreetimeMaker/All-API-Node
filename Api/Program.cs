using System.Net;
using System.Text.Json;
using AllApi.Features;
using AllApi.Infrastructure;
using AllApi.Metadata;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;

var sync = args.Contains("--sync-metadata");
var apply = args.Contains("--apply");
if (apply && !sync)
    throw new ArgumentException("--apply requires --sync-metadata");
var builder = WebApplication.CreateBuilder(
    args.Where(arg => arg is not "--sync-metadata" and not "--apply")
        .ToArray());
if (builder.Configuration["ASPNETCORE_URLS"] is null &&
    builder.Configuration["ASPNETCORE_HTTP_PORTS"] is null &&
    builder.Configuration["urls"] is null)
{
    var port = builder.Configuration["PORT"] ?? "3000";
    if (!int.TryParse(port, out var parsed) || parsed is < 1 or > 65535)
        throw new ArgumentException("PORT must be a valid TCP port");
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}
builder.WebHost.ConfigureKestrel(
    options => options.Limits.MaxRequestBodySize = 5 * 1024 * 1024);
builder.Services.AddCors(
    options => options.AddDefaultPolicy(
        policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
builder.Services
    .AddHttpClient("supabase",
                   client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler {
        AllowAutoRedirect = false
    });
builder.Services
    .AddHttpClient("github",
                   client =>
                   {
                       client.Timeout = TimeSpan.FromSeconds(30);
                       client.DefaultRequestHeaders.UserAgent.ParseAdd(
                           "FreetimeMaker-AllAPI/2.8.2");
                   })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler {
        AllowAutoRedirect = false
    });
builder.Services.AddHttpClient();
builder.Services.AddSingleton<SupabaseRestClient>();
builder.Services.AddMetadataServices();
builder.Services.Configure<ForwardedHeadersOptions>(
    options =>
    {
        options.ForwardedHeaders =
            ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        foreach (var value in (builder.Configuration["TRUSTED_PROXIES"] ?? "")
                     .Split(',', StringSplitOptions.RemoveEmptyEntries |
                                     StringSplitOptions.TrimEntries))
            options.KnownProxies.Add(IPAddress.Parse(value));
    });

var app = builder.Build();
if (sync)
{
    try
    {
        var results =
            await app.Services.GetRequiredService<IMetadataSyncService>()
                .SyncAllAsync(apply);
        Console.WriteLine(results.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true }));
    }
    catch (Exception)
    {
        app.Logger.LogError("Metadata synchronization failed or incomplete; " +
                            "verify configuration and retry");
        Environment.ExitCode = 1;
    }
    await app.DisposeAsync();
    return;
}
app.UseForwardedHeaders();
// Support the documented /api prefix as well as the existing Express /v1 and /v2 URLs.
app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api",
                                                        out var remaining))
            {
                context.Request.PathBase = context.Request.PathBase.Add("/api");
                context.Request.Path = remaining.HasValue ? remaining : "/";
            }
            await next(context);
        });
app.Use(async (context, next) =>
        {
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.XFrameOptions = "SAMEORIGIN";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            var size = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (size is { IsReadOnly : false } &&
                !context.Request.Path.Equals("/v2/lumastore/metadata/webhook"))
                size.MaxRequestBodySize = 100 * 1024;
            try
            {
                await next(context);
            }
            catch (OperationCanceledException)
                when (context.RequestAborted.IsCancellationRequested)
            {
            }
            catch (Exception error) when (!context.Response.HasStarted)
            {
                var status = error switch { ApiException api => api.StatusCode,
                                            JsonException => 400,
                                            BadHttpRequestException bad =>
                                                bad.StatusCode,
                                            _ => 500 };
                if (status >= 500)
                    app.Logger.LogError(
                        "Request failed: {Method} {Path} ({ErrorType})",
                        context.Request.Method, context.Request.Path,
                        error.GetType().Name);
                context.Response.StatusCode = status;
                await context.Response.WriteAsJsonAsync(
                    new { error = status == 400   ? "Invalid request"
                                  : status == 401 ? "Authorization required"
                                  : status == 413 ? "Request body too large"
                                                  : "Request failed" });
            }
        });
app.UseRouting();
app.UseCors();
app.UseStaticFiles();
const string apiVersion = "2.8.2";
var v2Endpoints = DiscoveryEndpoints("", includeV2: true);
app.MapGet("/", () => Results.Json(new {
    message = "Welcome to the All API!",
    api = new Dictionary<
        string, object> { ["version"] = apiVersion,
                          ["old v1 endpoints"] = DiscoveryEndpoints("/v1"),
                          ["v2 endpoints"] =
                              DiscoveryEndpoints("/v2", includeV2: true) }
}));
app.MapGet("/v1", () => Results.Json(new {
    message = "This API Version is deprecated please visit /v2 instead of /v1.",
    version = "1.5.0", endpoints = DiscoveryEndpoints("")
}));
app.MapGet("/v2",
           () => Results.Json(new { message = "Welcome to the All API v2!",
                                    version = apiVersion,
                                    endpoints = v2Endpoints }));
app.MapGet("/v1/health", () => Results.Json(new {
    status = "ok", service = "All API",
    timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
    checks = new {}
}));
app.MapGet("/v2/health", () => Results.Json(new { status = "ok" }));

static Dictionary<string, object> DiscoveryEndpoints(string prefix,
                                                     bool includeV2 = false)
{
    var endpoints = new Dictionary<
        string, object> { ["cross endpoints"] =
                              new { health = prefix + "/health",
                                    login = prefix + "/auth/login",
                                    logout = prefix + "/auth/logout" },
                          ["Wallora endpoints"] =
                              new { wallpapers =
                                        prefix + "/wallora/wallpapers" } };
    if (!includeV2)
        return endpoints;

    var luma = prefix + "/lumastore";
    var rating = luma + "/apps/:id/rating/me";
    var storeEndpoints =
        new Dictionary<string, string> { ["apps"] = luma + "/apps",
                                         ["appDetails"] = luma + "/apps/:id",
                                         ["ratings"] =
                                             luma + "/apps/:id/ratings",
                                         ["myRating"] = rating,
                                         ["setMyRating"] = "PUT " + rating,
                                         ["deleteMyRating"] =
                                             "DELETE " + rating };
    if (prefix.Length == 0)
        storeEndpoints["resolveSource"] =
            luma + ("/sources/" +
                    "resolve?url=<repository-or-direct-url>&platform=Android");
    endpoints["Luma Store endpoints"] = storeEndpoints;
    endpoints["MD-Blog endpoints"] =
        new { posts = "/blog/posts", postDetails = "/blog/posts/:slug",
              categories = "/blog/categories" };
    return endpoints;
}
app.MapAuthEndpoints();
app.MapWalloraEndpoints();
app.MapBlogEndpoints();
app.MapLumaEndpoints();
app.MapGameEndpoints();
app.MapMetadataEndpoints();
await app.RunAsync();

public partial class Program;
