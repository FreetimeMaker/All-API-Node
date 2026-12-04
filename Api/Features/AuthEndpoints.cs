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
            // Each original router owned a separate process-local account list.
            var accounts = new List<JsonObject>();
            var gate = new object();
            var group = endpoints.MapGroup($"/{version}/auth");
            group.MapGet("/config", (SupabaseRestClient client) => Results.Json(new
            {
                configured = client.IsConfigured(),
                hasUrl = !string.IsNullOrEmpty(client.Configuration["SUPABASE_URL"]),
                hasAnonKey = !string.IsNullOrEmpty(client.Configuration["SUPABASE_ANON_KEY"])
            }));
            group.MapGet("/login", (HttpContext context, SupabaseRestClient client) => Login(context, client, context.Request.Query["provider"].ToString()));
            group.MapGet("/login/{provider}", (string provider, HttpContext context, SupabaseRestClient client) => Login(context, client, provider));
            group.MapPost("/login", (HttpContext context, SupabaseRestClient client) => Login(context, client, null));
            group.MapPost("/logout", Logout);
            group.MapGet("/callback", CallbackPage);
            group.MapPost("/callback", Callback);
            group.MapGet("/me", (HttpContext context, SupabaseRestClient client) => ReadAccounts(context, client, accounts, gate, true));
            group.MapGet("/linked-accounts", (HttpContext context, SupabaseRestClient client) => ReadAccounts(context, client, accounts, gate, false));
            group.MapPost("/link-account", (HttpContext context, SupabaseRestClient client) => Link(context, client, accounts, gate));
            group.MapDelete("/link-account/{accountId}", (string accountId, HttpContext context, SupabaseRestClient client) => Unlink(accountId, context, client, accounts, gate));
        }
    }

    private static IResult Error(int status, string error, string message) => Results.Json(new { error, message }, statusCode: status);
    private static string Text(JsonNode? body, string key) => JsonTools.Text(body, key);
    private static string AuthMessage(ApiException ex) => ex.StatusCode is 401 or 403 ? "Authorization failed" : "Unable to validate Supabase user token";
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
        JsonObject? user = null;
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : "";
        if (token.Length > 0 && client.IsConfigured())
        {
            try { (user, _) = await client.AuthenticateAsync(context); }
            catch (ApiException) { }
            try { await client.SendAsync(HttpMethod.Post, "/auth/v1/logout", new[] { new KeyValuePair<string, string?>("scope", "global") }, token: token, cancellationToken: context.RequestAborted); }
            catch (ApiException) { /* Legacy logout succeeds even when revocation fails. */ }
        }
        return Results.Json(new { message = "Logout successful", user = user is null ? null : new { id = user["id"]?.DeepClone(), email = user["email"]?.DeepClone() } });
    }

    private static async Task<IResult> ReadAccounts(HttpContext context, SupabaseRestClient client, List<JsonObject> accounts, object gate, bool me)
    {
        try
        {
            var (user, _) = await client.AuthenticateAsync(context);
            JsonObject[] linked;
            lock (gate) linked = accounts.Where(x => Text(x, "userId") == Text(user, "id")).Select(x => (JsonObject)x.DeepClone()).ToArray();
            return me ? Results.Json(new { user, linkedAccounts = linked }) : Results.Json(new { count = linked.Length, accounts = linked });
        }
        catch (ApiException ex) { return Error(401, "Unauthorized", AuthMessage(ex)); }
    }

    private static async Task<IResult> Link(HttpContext context, SupabaseRestClient client, List<JsonObject> accounts, object gate)
    {
        try
        {
            var (user, _) = await client.AuthenticateAsync(context);
            var body = await Body(context);
            var accountId = Text(body, "accountId");
            if (string.IsNullOrWhiteSpace(accountId)) return Error(400, "Validation error", "accountId has to be a non-empty string");
            var provider = body.ContainsKey("provider") ? body["provider"]?.DeepClone() : JsonValue.Create("supabase");
            var userId = Text(user, "id");
            lock (gate)
            {
                var existing = accounts.FirstOrDefault(x => Text(x, "userId") == userId && Text(x, "accountId") == accountId.Trim() && JsonNode.DeepEquals(x["provider"], provider));
                if (existing is not null) return Results.Json(new { message = "Account already linked", account = existing.DeepClone() });
                var account = new JsonObject
                {
                    ["id"] = $"acct_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}", ["userId"] = userId,
                    ["accountId"] = accountId.Trim(), ["provider"] = provider,
                    ["providerUserId"] = body["providerUserId"]?.DeepClone() ?? JsonValue.Create(userId),
                    ["metadata"] = body.ContainsKey("metadata") ? body["metadata"]?.DeepClone() : new JsonObject(),
                    ["linkedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
                };
                accounts.Add(account);
                return Results.Json(new { message = "Account linked successfully", account = account.DeepClone() }, statusCode: 201);
            }
        }
        catch (ApiException ex) { return Error(401, "Unauthorized", AuthMessage(ex)); }
        catch (JsonException) { return Error(400, "Validation error", "Invalid JSON body"); }
    }

    private static async Task<IResult> Unlink(string accountId, HttpContext context, SupabaseRestClient client, List<JsonObject> accounts, object gate)
    {
        try
        {
            var (user, _) = await client.AuthenticateAsync(context);
            lock (gate)
            {
                var account = accounts.FirstOrDefault(x => Text(x, "userId") == Text(user, "id") && Text(x, "accountId") == accountId);
                if (account is null) return Error(404, "Not found", "Linked account was not found for this user");
                accounts.Remove(account);
                return Results.Json(new { message = "Account unlinked successfully", account = account.DeepClone() });
            }
        }
        catch (ApiException ex) { return Error(401, "Unauthorized", AuthMessage(ex)); }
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
  if(json.access_token){finalTarget.hash=new URLSearchParams({access_token:json.access_token,refresh_token:json.refresh_token || ''}).toString();try{localStorage.setItem('access_token',json.access_token);}catch(_){}}
  redirect(800);
  setTimeout(()=>{loaderEl.style.display='none';const link=document.createElement('a');link.href=finalTarget.toString();link.textContent='Zurück zur Website';statusEl.replaceChildren(document.createTextNode('Login erfolgreich! '),link);},3000);
 } catch(err){statusEl.textContent='Fehler bei der Verarbeitung: '+err.message;loaderEl.style.display='none';setTimeout(()=>{location.href=finalTarget.toString();},5000);}
})();
</script></body></html>
""";
}
