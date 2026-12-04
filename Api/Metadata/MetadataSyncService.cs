using System.Text.Json.Nodes;
using AllApi.Infrastructure;

namespace AllApi.Metadata;

public interface IMetadataSyncService
{
    Task<JsonObject> SyncRecordAsync(
        string table, string id, bool apply = true,
        CancellationToken cancellationToken = default);
    Task<JsonArray> SyncAllAsync(bool apply = false,
                                 CancellationToken cancellationToken = default);
}

public sealed class MetadataSyncService : IMetadataSyncService
{
    private readonly SupabaseRestClient database;
    private readonly IFastlaneMetadataService metadata;
    private readonly ILogger<MetadataSyncService> logger;
    public MetadataSyncService(SupabaseRestClient database,
                               IFastlaneMetadataService metadata,
                               ILogger<MetadataSyncService> logger)
    {
        this.database = database;
        this.metadata = metadata;
        this.logger = logger;
    }

    public static bool IsSupportedTable(string? table) => table is
        "store_apps" or "luma_submissions" or "store_app_platforms";
    private void RequireWriter()
    {
        if (string.IsNullOrWhiteSpace(
                database
                    .Configuration["LUMASTORE_SUPABASE_SERVICE_ROLE_KEY"]) ||
            !database.IsConfigured(luma: true, service: true))
            throw new InvalidOperationException(
                "Dedicated Luma Store service role is required");
    }
    private async Task<JsonArray> Rows(string table,
                                       Dictionary<string, string?> query,
                                       bool service, CancellationToken ct)
    {
        var data = await database.SendAsync(HttpMethod.Get, "/rest/v1/" + table,
                                            query, luma: true, service: service,
                                            cancellationToken: ct);
        return data as JsonArray ??
               throw new InvalidOperationException("Expected database rows");
    }
    private async Task<JsonObject> Read(string table, string id, bool service,
                                        CancellationToken ct)
    {
        var rows = await Rows(
            table,
            new() { ["select"] = "*",
                    ["id"] = "eq." + MetadataJson.FilterLiteral(id) },
            service, ct);
        return rows.Count == 1 && rows[0] is JsonObject row
                   ? row
                   : throw new InvalidOperationException(
                         $"Missing or ambiguous {table} record");
    }
    private static JsonObject Changes(JsonObject row, JsonObject values)
    {
        var patch = new JsonObject();
        foreach (var pair in values)
            if (!row.ContainsKey(pair.Key) ||
                !JsonNode.DeepEquals(row[pair.Key], pair.Value))
                patch[pair.Key] = pair.Value?.DeepClone();
        return patch;
    }
    private async Task Write(string table, JsonObject row, JsonObject patch,
                             CancellationToken ct)
    {
        var id = MetadataJson.Text(row["id"]) ??
                 throw new InvalidOperationException("Missing record id");
        // JSON stays out of URLs. Scalar guards close revision races where the schema supplies them;
        // a JSON-only edit after this read still requires a transaction/RPC for full atomicity.
        if (!JsonNode.DeepEquals(await Read(table, id, true, ct), row))
            throw new InvalidOperationException(
                $"{table} changed concurrently; stale snapshot");
        var query =
            new Dictionary<string, string?> { ["id"] =
                                                  "eq." +
                                                  MetadataJson.FilterLiteral(
                                                      id),
                                              ["select"] = "id" };
        foreach (var field in new[] { "updated_at", "status_updated_at",
                                      "status", "archived_at", "version",
                                      "version_code", "version_name",
                                      "repo_url", "source_code_url", "link",
                                      "download_url", "app_id", "platform",
                                      "developer_id", "user_id", "author_id",
                                      "separate_platform_repos" })
        {
            if (!row.TryGetPropertyValue(field, out var value))
                continue;
            if (value is null)
                query[field] = "is.null";
            else if (value is JsonValue scalar)
                query[field] = scalar.TryGetValue<string>(out var text)
                                   ? "eq." + MetadataJson.FilterLiteral(text)
                                   : "eq." + scalar.ToJsonString();
        }
        var response = await database.SendAsync(
            HttpMethod.Patch, "/rest/v1/" + table, query, patch, luma: true,
            service: true, prefer: "return=representation",
            cancellationToken: ct);
        if (response is not JsonArray { Count : 1 } rows ||
            rows[0] is not JsonObject written ||
            MetadataJson.Text(written["id"]) != id)
            throw new InvalidOperationException(
                $"{table} write denied or stale");
    }

    public async Task<JsonObject> SyncRecordAsync(
        string table, string id, bool apply = true,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedTable(table))
            throw new ArgumentException("Unsupported metadata table",
                                        nameof(table));
        if (apply)
            RequireWriter();
        var row = await Read(table, id, apply, cancellationToken);
        if (table == "store_app_platforms")
            return await SyncRecordAsync(
                "store_apps",
                MetadataJson.Text(row["app_id"]) ??
                    throw new InvalidOperationException("Missing app id"),
                apply, cancellationToken);
        var result = new JsonObject { ["table"] = table, ["id"] = id,
                                      ["changed"] = false,
                                      ["locales"] = new JsonArray() };
        if ((table == "luma_submissions" &&
             (MetadataJson.Text(row["status"])
                  ?.ToLowerInvariant() is "draft" or "archived")) ||
            !string.IsNullOrEmpty(MetadataJson.Text(row["archived_at"])))
        {
            result["skipped"] = "inactive";
            return result;
        }
        var platforms =
            table == "store_apps"
                ? await Rows(
                      "store_app_platforms",
                      new() { ["select"] = "*",
                              ["app_id"] =
                                  "eq." + MetadataJson.FilterLiteral(id) },
                      apply, cancellationToken)
                : row["platforms"] as JsonArray ?? new JsonArray();
        var artifact =
            platforms.OfType<JsonObject>().FirstOrDefault(MetadataJson.Android);
        if (artifact is null)
        {
            result["skipped"] = "no Android artifact";
            return result;
        }
        var repo = MetadataJson.FirstText(artifact["repoUrl"],
                                          artifact["repo_url"], row["repo_url"],
                                          row["source_code_url"], row["link"]);
        var version =
            MetadataJson.Text(artifact["versionCode"] ??
                              artifact["version_code"] ?? row["version_code"]);
        var fetched = await metadata.FetchAsync(
            repo, version, fresh: true, cancellationToken: cancellationToken);
        if (fetched is null || !MetadataJson.ListingComplete(fetched) ||
            fetched["localized_metadata"] is not
            JsonArray { Count : > 0 } localized ||
            !localized.All(n => n is JsonObject o &&
                                MetadataJson.ListingComplete(o)))
            throw new InvalidOperationException(
                "Fastlane metadata unavailable or incomplete; nothing written");
        result["locales"] = new JsonArray(
            localized.Select(n => n!["locale"]?.DeepClone()).ToArray());
        var values = MetadataJson.Values(fetched);
        var listingPatch = new JsonObject();
        if (table == "store_apps")
        {
            if (MetadataJson.Text(row["developer_id"])
                is { Length : > 0 } developer)
            {
                var profiles = await Rows(
                    "luma_developer_profiles",
                    new() { ["select"] = "display_name",
                            ["developer_id"] =
                                "eq." + MetadataJson.FilterLiteral(developer) },
                    apply, cancellationToken);
                if (profiles.Count > 1)
                    throw new InvalidOperationException(
                        "Ambiguous developer profile");
                if (profiles.FirstOrDefault() is JsonObject profile &&
                    MetadataJson.Text(profile["display_name"])?.Trim() is {
                        Length : > 0
                    } name)
                    values["developer_name"] = name;
            }
            listingPatch = Changes(
                artifact,
                new JsonObject { ["listing_metadata"] = MetadataJson.Merged(
                                     artifact["listing_metadata"] as JsonObject,
                                     fetched) });
        }
        else
        {
            var updated = platforms.DeepClone().AsArray();
            var target = updated[platforms.IndexOf(artifact)]!.AsObject();
            target["metadata"] =
                MetadataJson.Merged(target["metadata"] as JsonObject, fetched);
            values["platforms"] = updated;
        }
        var patch = Changes(row, values);
        var changed = patch.Count > 0 || listingPatch.Count > 0;
        result["changed"] = changed;
        if (!apply || !changed)
            return result;
        if (patch.Count > 0)
            await Write(table, row, patch, cancellationToken);
        if (listingPatch.Count > 0)
        {
            var current = await Read(table, id, true, cancellationToken);
            var expected = MetadataJson.Merged(row, patch);
            if (patch.Count > 0)
                expected.Remove("updated_at");
            if (expected.Any(pair => !current.ContainsKey(pair.Key) ||
                                     !JsonNode.DeepEquals(current[pair.Key],
                                                          pair.Value)))
                throw new InvalidOperationException("App changed concurrently");
            await Write("store_app_platforms", artifact, listingPatch,
                        cancellationToken);
        }
        return result;
    }

    public async Task<JsonArray> SyncAllAsync(
        bool apply = false, CancellationToken cancellationToken = default)
    {
        if (apply)
            RequireWriter();
        var results = new JsonArray();
        var failures = 0;
        for (var offset = 0;; offset += 100)
        {
            var rows = await Rows(
                "store_apps",
                new() { ["select"] = "id", ["archived_at"] = "is.null",
                        ["order"] = "id.asc",
                        ["offset"] = offset.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        ["limit"] = "100" },
                false, cancellationToken);
            foreach (var row in rows.OfType<JsonObject>())
            {
                var id = MetadataJson.Text(row["id"]) ??
                         throw new InvalidOperationException("Missing app id");
                try
                {
                    results.Add(await SyncRecordAsync("store_apps", id, apply,
                                                      cancellationToken));
                }
                catch (OperationCanceledException)
                    when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    failures++;
                    logger.LogError("Metadata sync incomplete for {AppId}", id);
                }
            }
            if (rows.Count < 100)
                break;
        }
        if (failures > 0)
            throw new InvalidOperationException(
                $"{failures} metadata sync failure(s); see diagnostics above");
        return results;
    }
}
