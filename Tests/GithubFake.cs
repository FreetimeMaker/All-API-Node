using System.Text.Json.Nodes;
using AllApi.Metadata;
using AllApi.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Regression;

sealed class GithubFake
{
    public const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public readonly HttpFake Http = new();
    public string FrenchTitle = "Titre";
    public bool FailSecondary;
    public bool MissingShots;
    public bool EmptyVersion;
    public readonly FastlaneMetadataService Service;
    public GithubFake()
    {
        Http.Respond = r => Task.FromResult(Handle(r));
        Service = new FastlaneMetadataService(Http, new SupabaseRestClient(Http, Fixtures.Config()), NullLogger<FastlaneMetadataService>.Instance);
    }
    static HttpResponseMessage Entries(string type, params string[] names) => HttpFake.Reply(new JsonArray(names.Select(n => (JsonNode)new JsonObject { ["name"] = n, ["type"] = type }).ToArray()));
    HttpResponseMessage Handle(Request request)
    {
        Check.Equal("GET", request.Method);
        var path = Uri.UnescapeDataString(request.Uri.AbsolutePath);
        if (request.Uri.Host == "raw.githubusercontent.com")
        {
            Check.Equal<string?>(null, request.Bearer); Check.True(path.Contains('/' + Sha + '/'), "Raw URL must be immutable");
            var text = path.EndsWith("42.txt") ? (EmptyVersion ? " " : "Version changes") : path.EndsWith("default.txt") ? "Default changes" :
                path.EndsWith("title.txt") ? (path.Contains("/fr-FR/") ? FrenchTitle : "Primary") :
                path.EndsWith("short_description.txt") ? (path.Contains("/es/") ? "Resumen" : "Short") : "Full";
            return HttpFake.Reply(" " + text + "\n");
        }
        Check.Equal("api.github.com", request.Uri.Host); Check.Equal("Bearer github-private", request.Bearer);
        if (path == "/repos/test/app") return HttpFake.Reply("""{"default_branch":"release/main"}""");
        if (path == "/repos/test/app/commits/release/main") return HttpFake.Reply(new JsonObject { ["sha"] = Sha });
        Check.Equal("?ref=" + Sha, request.Uri.Query);
        const string root = "/repos/test/app/contents/fastlane/metadata/android";
        if (path == root) return Entries("dir", "fr-FR", "images", "es", "en-US", "it", "../bad");
        var suffix = path[(root.Length + 1)..];
        if (suffix == "en-US") return Entries("file", "title.txt", "short_description.txt", "full_description.txt");
        if (suffix == "fr-FR") return Entries("file", "title.txt", "full_description.txt");
        if (suffix == "es") return Entries("file", "short_description.txt");
        if (suffix == "it") return Entries("file");
        if (suffix == "fr-FR/images" && FailSecondary) return HttpFake.Reply("private failure", 503);
        if (suffix == "en-US/changelogs") return Entries("file", "41.txt", "42.txt", "default.txt");
        if (suffix == "fr-FR/changelogs") return Entries("file", "41.txt", "default.txt");
        if (suffix == "es/changelogs") return Entries("file", "41.txt");
        if (suffix == "en-US/images") return Entries("file", "icon.webp", "featureGraphic.webp");
        if (suffix == "fr-FR/images") return Entries("file", "icon.png");
        if (suffix == "en-US/images/phoneScreenshots") return MissingShots ? Entries("file") : Entries("file", "10.webp", "2.png", "ignore.txt");
        if (suffix.EndsWith("/images") || suffix.EndsWith("/changelogs") || suffix.EndsWith("/images/phoneScreenshots")) return HttpFake.Reply("", 404);
        throw new Exception("Unexpected GitHub request " + request.Uri);
    }
    public Task<JsonObject?> Fetch(string? version = "42", bool fresh = false) => Service.FetchAsync("https://github.com/test/app", version, fresh);
}
