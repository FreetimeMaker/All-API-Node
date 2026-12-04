using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllApi.Infrastructure;

namespace AllApi.Metadata;

public interface IFastlaneMetadataService
{
    Task<JsonObject?> FetchAsync(string? repository, string? versionCode,
                                 bool fresh = false,
                                 CancellationToken cancellationToken = default);
    Task<JsonArray> EnrichAppsAsync(
        JsonArray apps, CancellationToken cancellationToken = default);
}

public sealed class FastlaneMetadataService : IFastlaneMetadataService
{
    private readonly IHttpClientFactory clients;
    private readonly SupabaseRestClient database;
    private readonly ILogger<FastlaneMetadataService> logger;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> cache = new();
    private long sequence;
    private sealed class Entry
    {
        public required Task<JsonObject?> Task { get; set; }
        public DateTimeOffset Expires = DateTimeOffset.MaxValue;
        public long Sequence;
    }
    public FastlaneMetadataService(IHttpClientFactory clients,
                                   SupabaseRestClient database,
                                   ILogger<FastlaneMetadataService> logger,
                                   TimeProvider? clock = null)
    {
        this.clients = clients;
        this.database = database;
        this.logger = logger;
        this.clock = clock ?? TimeProvider.System;
    }

    public async Task<JsonObject?> FetchAsync(
        string? repository, string? versionCode, bool fresh = false,
        CancellationToken cancellationToken = default)
    {
        var repo = Repository(repository);
        if (repo is null)
            return null;
        var key =
            new JsonArray(repo.ToLowerInvariant(), versionCode).ToJsonString();
        Task<JsonObject?> task;
        lock (gate)
        {
            if (!fresh && cache.TryGetValue(key, out var existing) &&
                (!existing.Task.IsCompleted ||
                 existing.Expires > clock.GetUtcNow()))
                task = existing.Task;
            else
            {
                // Publish the entry before starting I/O, including synchronously completing test handlers.
                var completion = new TaskCompletionSource<JsonObject?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var entry =
                    new Entry { Task = completion.Task, Sequence = ++sequence };
                cache[key] = entry;
                while (cache.Count > 200)
                    cache.Remove(cache.MinBy(pair => pair.Value.Sequence).Key);
                _ = CompleteAsync(entry, completion, repo, versionCode);
                task = completion.Task;
            }
        }
        // One caller's cancellation must not cancel a shared cache fill.
        var result = await task.WaitAsync(cancellationToken);
        return result?.DeepClone().AsObject();
    }

    private async Task
    CompleteAsync(Entry entry, TaskCompletionSource<JsonObject?> completion,
                  string repo, string? version)
    {
        JsonObject? result = null;
        try
        {
            result = await LoadAsync(repo, version);
        }
        catch (Exception)
        {
            logger.LogWarning("Fastlane metadata unavailable for {Repository}",
                              repo);
        }
        lock (gate) entry.Expires =
            clock.GetUtcNow().AddMinutes(result is null ? 1 : 5);
        completion.TrySetResult(result);
    }

    private static string? Repository(string? value)
    {
        // Inspect the original authority/path as well: Uri normalizes explicit ports and dot segments.
        if (value is null ||
            !Regex.IsMatch(value, @"\Ahttps://github\.com/[\w.-]+/[\w.-]+/?\z",
                           RegexOptions.IgnoreCase |
                               RegexOptions.CultureInvariant))
            return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return null;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 2)
            return null;
        parts[1] = Regex.Replace(parts[1], @"\.git$", "");
        if (parts.Any(p => p is "" or "." or ".."))
            return null;
        return string.Join('/', parts);
    }

    private async Task<string?> RequestAsync(string url, bool json = true,
                                             bool optional = false)
    {
        var uri = new Uri(url);
        if (uri.Scheme != "https" ||
            uri.Host is not("api.github.com" or
                            "raw.githubusercontent.com") ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new InvalidOperationException(
                "Untrusted GitHub metadata URL");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(
            json ? "application/vnd.github+json" : "text/plain"));
        var token = database.Configuration["GITHUB_TOKEN"];
        if (uri.Host == "api.github.com" && !string.IsNullOrEmpty(token))
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
        using var timeout =
            new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // WaitAsync also bounds handlers which ignore cancellation.
        using var response =
            await clients.CreateClient("github")
                .SendAsync(request, HttpCompletionOption.ResponseContentRead,
                           timeout.Token)
                .WaitAsync(timeout.Token);
        if (optional && response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode ||
            response.RequestMessage?.RequestUri?.Host != uri.Host)
            throw new HttpRequestException("GitHub metadata request failed");
        return await response.Content.ReadAsStringAsync(timeout.Token)
            .WaitAsync(timeout.Token);
    }

    private async Task<JsonObject> LoadAsync(string repo, string? version)
    {
        var api = $"https://api.github.com/repos/{repo}";
        var info = JsonNode.Parse((await RequestAsync(api))!)!;
        var branch = MetadataJson.Text(info["default_branch"]);
        if (string.IsNullOrEmpty(branch))
            throw new InvalidOperationException(
                "Repository has no default branch");
        var commit = JsonNode.Parse((await RequestAsync(
            api + "/commits/" + Uri.EscapeDataString(branch)))!)!;
        var sha = MetadataJson.Text(commit["sha"]);
        if (sha is null || !Regex.IsMatch(sha, "\\A[a-fA-F0-9]{40}\\z"))
            throw new InvalidOperationException("Invalid commit SHA");
        async Task<JsonArray> Contents(string path, bool optional = false)
        {
            var body = await RequestAsync(
                api + "/contents/" + path + "?ref=" + sha, optional: optional);
            return body is null ? new JsonArray()
                                : JsonNode.Parse(body) as JsonArray ??
                                      throw new InvalidOperationException(
                                          "Expected GitHub directory");
        }
        string Raw(string path) =>
            $"https://raw.githubusercontent.com/{repo}/{sha}/" +
            string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        const string root = "fastlane/metadata/android";
        string[] preferred = ["en-US", "en-GB", "de-DE", "en", "de"];
        int Rank(string locale)
        {
            var index = Array.IndexOf(preferred, locale);
            return index < 0 ? preferred.Length : index;
        }
        var locales = (await Contents(root))
                          .OfType<JsonObject>()
                          .Where(e => MetadataJson.Text(e["type"]) == "dir")
                          .Select(e => MetadataJson.Text(e["name"]) ?? "")
                          .Where(n => Regex.IsMatch(
                                     n, "\\A[a-z]{2,3}(?:-[a-z0-9]{2,8})*\\z",
                                     RegexOptions.IgnoreCase |
                                         RegexOptions.CultureInvariant))
                          .OrderBy(Rank)
                          .ThenBy(n => n, StringComparer.Ordinal)
                          .ToArray();
        var translations = new JsonObject[locales.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, locales.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (index, _) =>
            {
                var locale = locales[index];
                var path = root + "/" + Uri.EscapeDataString(locale);
                var files = await Contents(path);
                async Task<string> Text(string name) =>
                    files.OfType<JsonObject>().Any(
                        f => MetadataJson.Text(f["type"]) == "file" &&
                             MetadataJson.Text(f["name"]) == name)
                        ? (await RequestAsync(
                               Raw(root + "/" + locale + "/" + name), false,
                               true))
                                  ?.Trim() ??
                              ""
                        : "";
                var titleTask = Text("title.txt");
                var shortTask = Text("short_description.txt");
                var fullTask = Text("full_description.txt");
                var changesTask = Contents(path + "/changelogs", true);
                var imagesTask = Contents(path + "/images", true);
                var shotsTask =
                    Contents(path + "/images/phoneScreenshots", true);
                await Task.WhenAll(titleTask, shortTask, fullTask, changesTask,
                                   imagesTask, shotsTask);
                var changelog = "";
                foreach (var name in new[] { version is null
                                                 ? null
                                                 : version + ".txt",
                                             "default.txt" })
                {
                    if (name is not null &&
                        changesTask.Result.OfType<JsonObject>().Any(
                            f => MetadataJson.Text(f["type"]) == "file" &&
                                 MetadataJson.Text(f["name"]) == name))
                        changelog =
                            (await RequestAsync(Raw(root + "/" + locale +
                                                    "/changelogs/" + name),
                                                false, true))
                                ?.Trim() ??
                            "";
                    if (changelog.Length > 0)
                        break;
                }
                IEnumerable<string> Images(JsonArray entries) =>
                    entries.OfType<JsonObject>()
                        .Where(e => MetadataJson.Text(e["type"]) == "file")
                        .Select(e => MetadataJson.Text(e["name"]) ?? "")
                        .Where(n => !n.Contains('/') && !n.Contains('\\') &&
                                    Regex.IsMatch(n, @"\.(png|jpe?g|webp)$",
                                                  RegexOptions.IgnoreCase));
                var shots =
                    Images(shotsTask.Result)
                        .OrderBy(
                            n => n,
                            Comparer<string>.Create(
                                (a, b) =>
                                    CultureInfo.GetCultureInfo("en-US")
                                        .CompareInfo.Compare(
                                            a, b,
                                            CompareOptions.NumericOrdering)))
                        .Select(n => (JsonNode?)JsonValue.Create(
                                    Raw(root + "/" + locale +
                                        "/images/phoneScreenshots/" + n)))
                        .ToArray();
                var item =
                    new JsonObject { ["locale"] = locale,
                                     ["title"] = titleTask.Result,
                                     ["shortDescription"] = shortTask.Result,
                                     ["fullDescription"] = fullTask.Result,
                                     ["changelog"] = changelog,
                                     ["screenshots"] = new JsonArray(shots) };
                foreach (var stem in new[] { "icon", "featureGraphic" })
                {
                    var name = Images(imagesTask.Result)
                                   .FirstOrDefault(
                                       n => n[..n.LastIndexOf('.')] == stem);
                    if (name is not null)
                        item[stem] =
                            Raw(root + "/" + locale + "/images/" + name);
                }
                translations[index] = item;
            });
        var primary =
            translations.FirstOrDefault(MetadataJson.ListingComplete) ??
            throw new InvalidOperationException("No complete Fastlane locale");
        var localized = new JsonArray();
        foreach (var translation in translations)
        {
            var entry = primary.DeepClone().AsObject();
            foreach (var field in translation)
                if (field.Value is JsonArray array
                        ? array.Count > 0
                        : !string.IsNullOrEmpty(MetadataJson.Text(field.Value)))
                    entry[field.Key] = field.Value?.DeepClone();
            localized.Add(entry);
        }
        var result = primary.DeepClone().AsObject();
        result["localized_metadata"] = localized;
        result["commitSha"] = sha;
        result["branch"] = branch;
        return result;
    }

    public async Task<JsonArray> EnrichAppsAsync(
        JsonArray apps, CancellationToken cancellationToken = default)
    {
        var names = new Dictionary<string, string>();
        var ids = apps.OfType<JsonObject>()
                      .Select(a => MetadataJson.Text(a["developer_id"]))
                      .Where(s => !string.IsNullOrEmpty(s))
                      .Distinct()
                      .ToArray();
        if (ids.Length > 0 && database.IsConfigured(luma: true))
        {
            try
            {
                var profiles = await database.SendAsync(
                    HttpMethod.Get, "/rest/v1/luma_developer_profiles",
                    new Dictionary<string, string?> {
                        ["select"] = "developer_id,display_name",
                        ["developer_id"] =
                            "in.(" +
                            string.Join(
                                ',', ids.Select(MetadataJson.FilterLiteral)) +
                            ")"
                    },
                    luma: true, cancellationToken: cancellationToken);
                foreach (var p in (profiles as JsonArray ?? new JsonArray())
                             .OfType<JsonObject>())
                    if (MetadataJson.Text(p["developer_id"]) is {} id &&
                        MetadataJson.Text(p["display_name"])?.Trim() is {
                            Length : > 0
                        } name)
                        names[id] = name;
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                logger.LogWarning("Luma profile metadata unavailable");
            }
        }
        var results = await Task.WhenAll(apps.Select(
            async node =>
            {
                if (node is not JsonObject app)
                    return node?.DeepClone();
                var result = app.DeepClone().AsObject();
                if (MetadataJson.Text(app["developer_id"]) is {} id &&
                    names.TryGetValue(id, out var name))
                    result["developer_name"] = name;
                var android = (app["platforms"] as JsonArray)
                                  ?.OfType<JsonObject>()
                                  .FirstOrDefault(MetadataJson.Android);
                if (android is null)
                    return result;
                var repo =
                    MetadataJson.FirstText(android["repo_url"], app["repo_url"],
                                           app["source_code_url"]);
                var metadata = await FetchAsync(
                    repo,
                    MetadataJson.Text(android["version_code"] ??
                                      app["version_code"]),
                    cancellationToken: cancellationToken);
                if (metadata is null)
                    return result;
                MetadataJson.Merge(result, MetadataJson.Values(metadata));
                foreach (var platform in (result["platforms"] as JsonArray ??
                                          new JsonArray())
                             .OfType<JsonObject>()
                             .Where(MetadataJson.Android))
                    platform["listing_metadata"] = MetadataJson.Merged(
                        platform["listing_metadata"] as JsonObject, metadata);
                return result;
            }));
        return new JsonArray(results);
    }
}

internal static class MetadataJson
{
    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
        : node is JsonValue ? node.ToJsonString()
                            : null;
    internal static string? FirstText(params JsonNode?[] nodes) =>
        nodes.Select(Text).FirstOrDefault(s => !string.IsNullOrEmpty(s));
    internal static bool Android(JsonObject row) => string.Equals(
        Text(row["platform"]), "android", StringComparison.OrdinalIgnoreCase);
    internal static string FilterLiteral(string? value) =>
        value is not null && Regex.IsMatch(value, @"\A[a-zA-Z0-9_-]+\z")
            ? value
            : "\"" + (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") +
                  "\"";
    internal static void Merge(JsonObject target, JsonObject values)
    {
        foreach (var pair in values)
            target[pair.Key] = pair.Value?.DeepClone();
    }
    internal static JsonObject Merged(JsonObject? original, JsonObject values)
    {
        var result = original?.DeepClone().AsObject() ?? new JsonObject();
        Merge(result, values);
        return result;
    }
    internal static bool ListingComplete(JsonObject item) =>
        new[] { "title", "shortDescription", "fullDescription", "changelog",
                "locale" }
            .All(k => item[k] is JsonValue v &&
                      v.TryGetValue<string>(out var s) &&
                      !string.IsNullOrWhiteSpace(s)) &&
        item["screenshots"] is JsonArray { Count : > 0 } shots &&
        shots.All(n => n is JsonValue v && v.TryGetValue<string>(out var s) &&
                       !string.IsNullOrEmpty(s));
    internal static JsonObject Values(JsonObject metadata)
    {
        var result = new JsonObject();
        foreach (var (target, source)
                     in new[] { ("name", "title"),
                                ("short_description", "shortDescription"),
                                ("description", "fullDescription"),
                                ("changelog", "changelog"),
                                ("screenshots", "screenshots"),
                                ("localized_metadata", "localized_metadata") })
            result[target] = metadata[source]?.DeepClone();
        if (!string.IsNullOrEmpty(Text(metadata["icon"])))
            result["icon_url"] = metadata["icon"]!.DeepClone();
        return result;
    }
}
