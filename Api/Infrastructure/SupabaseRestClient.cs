using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AllApi.Infrastructure;

// Stateless per-request credentials keep user tokens isolated from the shared HttpClient.
public sealed class SupabaseRestClient(IHttpClientFactory clients,
                                       IConfiguration configuration)
{
    public IConfiguration Configuration { get; } = configuration;
    private string? Key(bool luma, bool service) =>
        service ? Configuration[luma ? "LUMASTORE_SUPABASE_SERVICE_ROLE_KEY"
                                     : "SUPABASE_SERVICE_ROLE_KEY"]
        : luma  ? Configuration["LUMASTORE_SUPABASE_PUBLISHABLE_KEY"] ??
                      "sb_publishable_HlppI4ILiXV7DZkpyrDEhQ_ytb2vV6g"
                : Configuration["SUPABASE_ANON_KEY"] ??
                      Configuration["NEXT_PUBLIC_SUPABASE_PUBLISHABLE_KEY"];

    public string BaseUrl(bool luma = false) =>
        (luma ? Configuration["LUMASTORE_SUPABASE_URL"] ??
                    "https://ndlaevedujqxhygbyxfh.supabase.co"
              : Configuration["SUPABASE_URL"] ??
                    Configuration["NEXT_PUBLIC_SUPABASE_URL"] ?? "")
            .TrimEnd('/');

    public bool IsConfigured(bool luma = false, bool service = false) =>
        Uri.TryCreate(BaseUrl(luma), UriKind.Absolute, out var uri) &&
        (uri.Scheme == "https" || uri.IsLoopback && uri.Scheme == "http") &&
        !string.IsNullOrWhiteSpace(Key(luma, service));

    public async Task<JsonNode?> SendAsync(
        HttpMethod method, string path,
        IEnumerable<KeyValuePair<string, string?>>? query = null,
        JsonNode? body = null, bool luma = false, string? token = null,
        bool service = false, string? prefer = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured(luma, service))
            throw new ApiException(503,
                                   "Supabase credentials are not configured");
        if (!path.StartsWith('/') || path.StartsWith("//") ||
            path.Contains('?') || path.Contains('#') || path.Contains(".."))
            throw new ArgumentException("Expected a relative Supabase API path",
                                        nameof(path));
        var suffix =
            query is null
                ? ""
                : string.Join(
                      '&',
                      query.Where(pair => pair.Value is not null)
                          .Select(
                              pair =>
                                  $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}"));
        using var request = new HttpRequestMessage(
            method,
            BaseUrl(luma) + path + (suffix.Length > 0 ? "?" + suffix : ""));
        var key = Key(luma, service)!;
        request.Headers.TryAddWithoutValidation("apikey", key);
        // New sb_publishable/sb_secret keys are API keys, not JWT bearer tokens.
        var bearer =
            token ??
            (key.StartsWith("eyJ", StringComparison.Ordinal) ? key : null);
        if (!string.IsNullOrWhiteSpace(bearer))
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", bearer);
        if (prefer is not null)
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = new StringContent(
                body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await clients.CreateClient("supabase")
                                 .SendAsync(request, cancellationToken);
        var content =
            await response.Content.ReadAsStringAsync(cancellationToken);
        JsonNode? result = null;
        if (content.Length > 0)
        {
            try
            {
                result = JsonNode.Parse(content);
            }
            catch (JsonException) when (!response.IsSuccessStatusCode)
            {
            }
        }
        if (!response.IsSuccessStatusCode)
        {
            var code = JsonTools.Text(result, "code");
            // Backend payloads may include secrets; expose only status and machine-readable code.
            throw new ApiException((int)response.StatusCode,
                                   "Supabase request failed",
                                   code.Length > 0 ? code : null);
        }
        return result;
    }

    public async Task<(JsonObject User, string Token)> AuthenticateAsync(
        HttpContext context, bool luma = false)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var token =
            header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? header[7..].Trim()
                : "";
        if (token.Length == 0)
            throw new ApiException(
                401, "Authorization header with Bearer token is required");
        var user = await SendAsync(
            HttpMethod.Get, "/auth/v1/user", luma: luma, token: token,
            cancellationToken: context.RequestAborted) as JsonObject;
        if (user is null ||
            string.IsNullOrWhiteSpace(JsonTools.Text(user, "id")))
            throw new ApiException(401,
                                   "Unable to validate Supabase user token");
        return (user, token);
    }
}
