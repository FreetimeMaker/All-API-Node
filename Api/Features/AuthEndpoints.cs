using System.Text.Json;
using System.Text.Json.Nodes;
using AllApi.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

namespace AllApi.Features;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        foreach (var version in new[] { "v1", "v2" })
        {
            var group = endpoints.MapGroup($"/{version}/auth");
            group.AddEndpointFilter(async (invocation, next) =>
            {
                invocation.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(invocation);
            });
            group.MapGet("/config", (SupabaseRestClient client) => Results.Json(new
            {
                configured = client.IsConfigured(),
                hasUrl = !string.IsNullOrWhiteSpace(client.BaseUrl()),
                hasAnonKey = !string.IsNullOrWhiteSpace(client.Configuration["SUPABASE_ANON_KEY"] ?? client.Configuration["NEXT_PUBLIC_SUPABASE_PUBLISHABLE_KEY"])
            }));
            group.MapGet("/login", (HttpContext context, SupabaseRestClient client) => Login(context, client, context.Request.Query["provider"].ToString()));
            group.MapGet("/login/{provider}", (string provider, HttpContext context, SupabaseRestClient client) => Login(context, client, provider));
            group.MapPost("/login", (HttpContext context, SupabaseRestClient client) => Login(context, client, null));
            group.MapPost("/logout", Logout);
            group.MapGet("/callback", CallbackPage);
            group.MapPost("/callback", Callback);
            group.MapGet("/me", (HttpContext context, SupabaseRestClient client) => ReadAccounts(context, client, true));
            group.MapGet("/linked-accounts", (HttpContext context, SupabaseRestClient client) => ReadAccounts(context, client, false));
            group.MapPost("/link-account", Link);
            group.MapDelete("/link-account/{accountId}", Unlink);
        }
    }

    private static IResult Error(int status, string error, string message) => Results.Json(new { error, message }, statusCode: status);
    private static string Text(JsonNode? body, string key) => JsonTools.Text(body, key);
    private static IResult AuthenticationFailure(ApiException error) => Error(
        error.StatusCode is 401 or 403 ? 401 : error.StatusCode is 429 or 503 ? error.StatusCode : 502,
        "Authentication failed", "Unable to validate Supabase user token");
    private static IResult OperationFailure(ApiException error, string operation) => Error(
        error.StatusCode >= 500 ? 502 : error.StatusCode, operation, "Supabase Auth could not complete the operation");
    private static async Task<JsonObject> Body(HttpContext context) => context.Request.ContentLength == 0
        ? new JsonObject() : await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? new JsonObject();

    private static string[] AllowedOrigins(SupabaseRestClient client, HttpRequest request)
    {
        var origins = new List<string> { $"{request.Scheme}://{request.Host}" };
        // Explicit opt-in for cross-origin token handoff; never trust arbitrary next URLs.
        origins.AddRange((client.Configuration["SUPABASE_ALLOWED_REDIRECT_ORIGINS"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (Uri.TryCreate(client.Configuration["SUPABASE_DEFAULT_REDIRECT"], UriKind.Absolute, out var configured)) origins.Add(configured.GetLeftPart(UriPartial.Authority));
        return origins.Where(x => Uri.TryCreate(x, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            .Select(x => new Uri(x).GetLeftPart(UriPartial.Authority)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool SafeRedirect(string value, HttpRequest request, string[] origins, out string target)
    {
        target = "";
        if (value.Any(char.IsControl) || value.Contains('\\')) return false;
        if (!Uri.TryCreate(new Uri($"{request.Scheme}://{request.Host}/"), value, out var uri) || uri.UserInfo.Length > 0) return false;
        if (uri.Scheme != "geoweather" && !(uri.Scheme is "http" or "https" && origins.Contains(uri.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase))) return false;
        target = uri.AbsoluteUri;
        return true;
    }

    private static async Task<IResult> Login(HttpContext context, SupabaseRestClient client, string? provider)
    {
        try
        {
            var body = HttpMethods.IsPost(context.Request.Method) ? await Body(context) : new JsonObject();
            provider = (provider ?? Text(body, "provider")).Trim().ToLowerInvariant();
            if (provider.Length == 0) return Error(400, "Validation error", "provider is required, e.g. github, google, gitlab");
            if (!client.IsConfigured()) return Error(500, "Configuration error", "Supabase credentials are not configured");
            var origins = AllowedOrigins(client, context.Request);
            var baseUrl = (client.Configuration["SUPABASE_DEFAULT_REDIRECT"] ?? $"{context.Request.Scheme}://{context.Request.Host}").TrimEnd('/');
            // Preserve the legacy default, including v2's v1 callback path.
            const string callback = "/api/v1/auth/callback";
            var redirect = Text(body, "redirectTo");
            if (redirect.Length == 0) redirect = context.Request.Query["redirectTo"].ToString();
            if (redirect.Length == 0) redirect = baseUrl + callback;
            if (!SafeRedirect(redirect, context.Request, origins, out var redirectTo)) return Error(400, "Validation error", "redirectTo is not an allowed redirect URL");
            var next = Text(body, "next");
            if (next.Length == 0) next = context.Request.Query["next"].ToString();
            if (next.Length > 0)
            {
                if (!SafeRedirect(next, context.Request, origins, out _)) return Error(400, "Validation error", "next is not an allowed redirect URL");
                if (redirectTo.Contains(callback, StringComparison.Ordinal) && !QueryHelpers.ParseQuery(new Uri(redirectTo).Query).ContainsKey("next")) redirectTo = QueryHelpers.AddQueryString(redirectTo, "next", next);
            }
            var redirectUrl = QueryHelpers.AddQueryString(client.BaseUrl().TrimEnd('/') + "/auth/v1/authorize", new Dictionary<string, string?> { ["provider"] = provider, ["redirect_to"] = redirectTo });
            return HttpMethods.IsGet(context.Request.Method) || context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
                ? Results.Redirect(redirectUrl) : Results.Json(new { message = "OAuth login initiated", provider, redirectUrl, redirectTo });
        }
        catch (JsonException) { return Error(400, "Validation error", "Invalid JSON body"); }
        catch (UriFormatException) { return Error(400, "Validation error", "Invalid redirect URL"); }
    }

    private static async Task<IResult> Logout(HttpContext context, SupabaseRestClient client)
    {
        (JsonObject User, string Token) session;
        try { session = await client.AuthenticateAsync(context); }
        catch (ApiException error) { return AuthenticationFailure(error); }
        try
        {
            await client.SendAsync(HttpMethod.Post, "/auth/v1/logout",
                new Dictionary<string, string?> { ["scope"] = "global" }, token: session.Token,
                cancellationToken: context.RequestAborted);
            return Results.Json(new { message = "Logout successful", user = new { id = session.User["id"]?.DeepClone(), email = session.User["email"]?.DeepClone() } });
        }
        catch (ApiException error) { return OperationFailure(error, "Logout failed"); }
    }

    private static async Task<IResult> ReadAccounts(HttpContext context, SupabaseRestClient client, bool me)
    {
        try
        {
            var (user, _) = await client.AuthenticateAsync(context);
            var identities = (user["identities"] as JsonArray)?.DeepClone().AsArray() ?? new JsonArray();
            return me ? Results.Json(new { user, linkedAccounts = identities }) : Results.Json(new { count = identities.Count, accounts = identities });
        }
        catch (ApiException error) { return AuthenticationFailure(error); }
    }

    private static async Task<IResult> Link(HttpContext context, SupabaseRestClient client)
    {
        (JsonObject User, string Token) session;
        try { session = await client.AuthenticateAsync(context); }
        catch (ApiException error) { return AuthenticationFailure(error); }
        try
        {
            var body = await Body(context);
            if (body.Any(field => field.Key is not ("provider" or "redirectTo")))
                return Error(400, "Validation error", "Only provider and redirectTo are accepted; identities are managed by Supabase");
            var provider = body["provider"] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim().ToLowerInvariant() : "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(provider, @"\A[a-z][a-z0-9:_-]*\z"))
                return Error(400, "Validation error", "A Supabase OAuth provider is required");
            var query = new Dictionary<string, string?> { ["provider"] = provider, ["skip_http_redirect"] = "true" };
            if (body.ContainsKey("redirectTo"))
            {
                if (body["redirectTo"] is not JsonValue redirectValue || !redirectValue.TryGetValue<string>(out var redirect) ||
                    !SafeRedirect(redirect, context.Request, AllowedOrigins(client, context.Request), out var redirectTo))
                    return Error(400, "Validation error", "redirectTo is not an allowed redirect URL");
                query["redirect_to"] = redirectTo;
            }
            // Supabase starts the provider verification flow; no local identity is created.
            var result = await client.SendAsync(HttpMethod.Get, "/auth/v1/user/identities/authorize", query,
                token: session.Token, cancellationToken: context.RequestAborted);
            var url = Text(result, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var authorize) || authorize.Scheme != "https" || authorize.UserInfo.Length > 0)
                return Error(502, "Identity linking failed", "Supabase did not return a valid authorization URL");
            return Results.Json(new { message = "Identity linking initiated", provider, redirectUrl = url });
        }
        catch (ApiException error) { return OperationFailure(error, "Identity linking failed"); }
        catch (JsonException) { return Error(400, "Validation error", "Invalid JSON body"); }
    }

    private static async Task<IResult> Unlink(string accountId, HttpContext context, SupabaseRestClient client)
    {
        (JsonObject User, string Token) session;
        try { session = await client.AuthenticateAsync(context); }
        catch (ApiException error) { return AuthenticationFailure(error); }
        if (!Guid.TryParseExact(accountId, "D", out _)) return Error(400, "Validation error", "A Supabase identity_id UUID is required");
        var identity = (session.User["identities"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(item => Text(item, "identity_id").Equals(accountId, StringComparison.OrdinalIgnoreCase));
        if (identity is null) return Error(404, "Not found", "Supabase identity was not found for this user");
        try
        {
            await client.SendAsync(HttpMethod.Delete, "/auth/v1/user/identities/" + accountId,
                token: session.Token, cancellationToken: context.RequestAborted);
            return Results.Json(new { message = "Account unlinked successfully", account = identity.DeepClone() });
        }
        catch (ApiException error) { return OperationFailure(error, "Identity unlink failed"); }
    }

    private static async Task<IResult> Callback(HttpContext context, SupabaseRestClient client)
    {
        try
        {
            var body = await Body(context);
            var error = Text(body, "error");
            if (error.Length > 0) return Results.Json(new { error = "Authentication failed", error_code = error, message = Uri.UnescapeDataString(Text(body, "error_description") is { Length: > 0 } description ? description : error) }, statusCode: 401);
            var token = Text(body, "access_token");
            if (token.Length == 0) return Error(400, "Validation error", "access_token is required");
            if (!client.IsConfigured()) return Error(500, "Configuration error", "Supabase credentials are not configured");
            JsonNode? user;
            try { user = await client.SendAsync(HttpMethod.Get, "/auth/v1/user", token: token, cancellationToken: context.RequestAborted); }
            catch (ApiException) { return Error(401, "Invalid token", "Unable to validate token"); }
            if (user is not JsonObject) return Error(401, "Invalid token", "Unable to validate token");
            // An anonymous object retains the legacy snake_case session fields.
            return body.ContainsKey("refresh_token")
                ? Results.Json(new { user, access_token = token, refresh_token = body["refresh_token"]?.DeepClone() })
                : Results.Json(new { user, access_token = token });
        }
        catch (JsonException) { return Error(400, "Validation error", "Invalid JSON body"); }
    }

    private static IResult CallbackPage(HttpContext context, SupabaseRestClient client)
    {
        context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content(CallbackHtml.Replace("__ALLOWED_ORIGINS__", JsonSerializer.Serialize(AllowedOrigins(client, context.Request))), "text/html; charset=utf-8");
    }

    private const string CallbackHtml = """
<!doctype html>
<html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Auth callback</title>
<style>
body{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;display:flex;justify-content:center;align-items:center;height:100vh;margin:0;background:#f4f7f9}.card{background:white;padding:2rem;border-radius:8px;box-shadow:0 4px 6px #0002;text-align:center;max-width:90%;width:400px}.spinner{border:3px solid #0002;width:36px;height:36px;border-radius:50%;border-left-color:#09f;animation:spin 1s linear infinite;margin:0 auto 1rem}@keyframes spin{to{transform:rotate(360deg)}}#status{color:#333;line-height:1.4}
</style></head><body><div class="card"><div id="loader" class="spinner"></div><p id="status">Wird verarbeitet...</p></div>
<script>
(async function(){
 const statusEl=document.getElementById('status'),loaderEl=document.getElementById('loader');
 const allowed=__ALLOWED_ORIGINS__;
 function safeTarget(value){
  try {
   if (/[\\\x00-\x1f\x7f]/.test(value)) throw new Error('Invalid URL');
   if (!/^[a-z][a-z0-9+.-]*:/i.test(value) && value.includes('.') && !value.startsWith('/')) value='https://'+value;
   const url=new URL(value,location.origin);
   if(url.username || url.password) throw new Error('Invalid URL');
   if(url.protocol==='geoweather:' || (['https:','http:'].includes(url.protocol) && allowed.includes(url.origin))) return url;
  } catch (_) {}
  return new URL('/',location.origin);
 }
 let finalTarget=new URL('/',location.origin);
 try {
  const payload=Object.create(null);
  for(const [k,v] of new URLSearchParams(location.search)) payload[k]=v;
  for(const [k,v] of new URLSearchParams(location.hash.slice(1))) payload[k]=v;
  let next=payload.next || '';
  if(!next && document.referrer){try{if(new URL(document.referrer).origin===location.origin) next=document.referrer;}catch(_){}}
  finalTarget=safeTarget(next || '/');
  const redirect=delay=>setTimeout(()=>{location.href=finalTarget.toString();},delay);
  if(payload.error){statusEl.textContent='Login fehlgeschlagen: '+(payload.error_description || payload.error);loaderEl.style.display='none';redirect(3000);return;}
  if(!payload.access_token){statusEl.textContent='Kein Access-Token gefunden. Leite weiter...';redirect(2000);return;}
  const resp=await fetch(location.pathname,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(payload)});
  const json=await resp.json();
  if(!resp.ok){statusEl.textContent='Login fehlgeschlagen: '+(json.message || 'Serverfehler');loaderEl.style.display='none';redirect(3000);return;}
  statusEl.textContent='Login erfolgreich! Leite weiter...';
  if(json.access_token){finalTarget.hash=new URLSearchParams({access_token:json.access_token,refresh_token:json.refresh_token || ''}).toString();}
  redirect(800);
  setTimeout(()=>{loaderEl.style.display='none';const link=document.createElement('a');link.href=finalTarget.toString();link.textContent='Zurück zur Website';statusEl.replaceChildren(document.createTextNode('Login erfolgreich! '),link);},3000);
 } catch(err){statusEl.textContent='Fehler bei der Verarbeitung: '+err.message;loaderEl.style.display='none';setTimeout(()=>{location.href=finalTarget.toString();},5000);}
})();
</script></body></html>
""";
}
