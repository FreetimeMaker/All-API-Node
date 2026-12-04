using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AllApi.Metadata;

public static class MetadataEndpoints
{
    /// <summary>Register once; all metadata caches and services have singleton lifetimes.</summary>
    public static IServiceCollection AddMetadataServices(
        this IServiceCollection services)
    {
        services.AddSingleton<FastlaneMetadataService>();
        services.AddSingleton<IFastlaneMetadataService>(
            sp => sp.GetRequiredService<FastlaneMetadataService>());
        services.AddSingleton<MetadataSyncService>();
        services.AddSingleton<IMetadataSyncService>(
            sp => sp.GetRequiredService<MetadataSyncService>());
        return services;
    }

    public static IEndpointRouteBuilder MapMetadataEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v2/lumastore/metadata/webhook", HandleWebhookAsync);
        return endpoints;
    }

    // Public for framework-free request/response tests with DefaultHttpContext.
    public static async Task<IResult> HandleWebhookAsync(
        HttpContext context, SupabaseRestClient database,
        IMetadataSyncService synchronize, ILogger<MetadataSyncService> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        var secret =
            database.Configuration["LUMASTORE_METADATA_WEBHOOK_SECRET"];
        if (string.IsNullOrEmpty(secret))
            return Error(503, "Metadata webhook is not configured");
        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(
            context.Request.Headers.Authorization.ToString()));
        var expected =
            SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + secret));
        if (!CryptographicOperations.FixedTimeEquals(supplied, expected))
            return Error(401, "Invalid webhook authorization");
        JsonObject? body;
        try
        {
            body = await JsonNode.ParseAsync(
                context.Request.Body, cancellationToken: context.RequestAborted)
                       as JsonObject;
        }
        catch (JsonException)
        {
            return Error(
                400,
                "Expected a public Luma Store INSERT/UPDATE database webhook");
        }
        var table = MetadataJson.Text(body?["table"]);
        var record = body?["record"] as JsonObject;
        var idNode = record?["id"];
        var id =
            idNode is JsonValue value && value.TryGetValue<string>(out var text)
                ? text
                : null;
        if (MetadataJson.Text(body?["schema"]) != "public" ||
            !MetadataSyncService.IsSupportedTable(table) ||
            MetadataJson.Text(body?["type"]) is not("INSERT" or "UPDATE") ||
            id is null ||
            !Regex.IsMatch(
                id,
                "\\A[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}\\z"))
            return Error(
                400,
                "Expected a public Luma Store INSERT/UPDATE database webhook");
        try
        {
            if (string.IsNullOrWhiteSpace(
                    database.Configuration
                    ["LUMASTORE_SUPABASE_SERVICE_ROLE_KEY"]) ||
                !database.IsConfigured(luma: true, service: true))
                throw new InvalidOperationException(
                    "Dedicated service role not configured");
            // Event data is untrusted; synchronize loads the current database snapshot by identity.
            var result = await synchronize.SyncRecordAsync(
                table!, id, true, context.RequestAborted);
            var response = result.DeepClone().AsObject();
            response["ok"] = true;
            return Results.Json(response);
        }
        catch (Exception)
        {
            // Do not log exception messages, request headers, or backend response bodies containing secrets.
            logger.LogError("Luma metadata webhook failed for {Table}/{Id}",
                            table, id);
            return Error(
                503, "Metadata sync failed or incomplete; retry this event");
        }
    }

    private static IResult Error(int status, string message) =>
        Results.Json(new { error = message }, statusCode: status);
}
