import express = require('express')
import type { Request, Response, NextFunction } from 'express'
const router = express.Router()
const callbackPath = '/api/v1/auth/callback'

type AuthUser = Record<string, unknown> & {
    id: string
    email?: string
    identities?: unknown[]
}
type AuthConfig = ReturnType<typeof configuration>
type SendAsUser = (
    method: string,
    path: string,
    query?: Record<string, string>
) => Promise<any>
type AuthHandler<Params = Record<string, string>> = (
    req: Request<Params>,
    res: Response,
    user: AuthUser,
    send: SendAsUser
) => unknown | Promise<unknown>
const isObject = (value: unknown): value is Record<string, unknown> =>
    value !== null && typeof value === 'object' && !Array.isArray(value)
const text = (object: object, key: string): string =>
    Object.hasOwn(object, key) &&
    typeof (object as Record<string, unknown>)[key] === 'string'
        ? object[key]
        : ''
const error = (res: Response, status: number, name: string, message: string) =>
    res.status(status).json({ error: name, message })
const validationError = (res: Response, message: string) =>
    error(res, 400, 'Validation error', message)
const configurationError = (res: Response) =>
    error(
        res,
        500,
        'Configuration error',
        'Supabase credentials are not configured'
    )

function parseUrl(value: string, base?: string): URL | null {
    if (/[\\\p{Cc}]/u.test(value)) return null
    try {
        const url = new URL(value, base)
        return url.username || url.password ? null : url
    } catch {
        return null
    }
}

function isHttp(url: URL | null): url is URL {
    return url?.protocol === 'https:' || url?.protocol === 'http:'
}

function configuration() {
    const base = (
        process.env.SUPABASE_URL ??
        process.env.NEXT_PUBLIC_SUPABASE_URL ??
        ''
    ).trim()
    const key = (
        process.env.SUPABASE_ANON_KEY ??
        process.env.NEXT_PUBLIC_SUPABASE_PUBLISHABLE_KEY ??
        ''
    ).trim()
    const url = parseUrl(base)
    const loopback =
        url && /^(?:localhost|127\.\d+\.\d+\.\d+|\[::1\])$/.test(url.hostname)
    const configured = Boolean(
        key &&
        url &&
        !/[?#]/.test(base) &&
        (url.protocol === 'https:' || (url.protocol === 'http:' && loopback))
    )
    return {
        configured,
        hasUrl: Boolean(base.replace(/\/+$/, '')),
        hasAnonKey: Boolean(key),
        base: url?.href.replace(/\/+$/, ''),
        key,
    }
}

function requestOrigin(req: Request) {
    // Ignore forwarded host headers; Express controls whether the proxy scheme is trusted.
    const host = req.get('host') || ''
    if (!host || /[\s/@?#%]/.test(host)) return undefined
    const url = parseUrl(`${req.protocol}://${host}`)
    return isHttp(url) ? url.origin : undefined
}

function allowedOrigins(req: Request) {
    const extra = (process.env.SUPABASE_ALLOWED_REDIRECT_ORIGINS ?? '').split(
        ','
    )
    const configured = [...extra, process.env.SUPABASE_DEFAULT_REDIRECT ?? '']
        .map((value) => parseUrl(value.trim()))
        .filter(isHttp)
        .map((url) => url.origin)
    return [...new Set([requestOrigin(req), ...configured].filter(Boolean))]
}

function safeRedirect(
    value: string,
    req: Request,
    origins = allowedOrigins(req)
) {
    const url = parseUrl(value, requestOrigin(req))
    return url &&
        (url.protocol === 'geoweather:' ||
            (isHttp(url) && origins.includes(url.origin)))
        ? url
        : null
}

function supabaseUrl(
    config: AuthConfig,
    path: string,
    query?: Record<string, string>
) {
    const url = new URL(`${config.base}/auth/v1${path}`)
    for (const [key, value] of Object.entries(query ?? {}))
        url.searchParams.set(key, value)
    return url
}

class AuthError extends Error {
    status: number
    constructor(status: number) {
        super('Supabase Auth request failed')
        this.status = status
    }
}

async function send(
    config: AuthConfig,
    token: string,
    method: string,
    path: string,
    query?: Record<string, string>
) {
    if (!config.configured) throw new AuthError(503)
    try {
        const response = await fetch(supabaseUrl(config, path, query), {
            method,
            redirect: 'error',
            headers: {
                apikey: config.key,
                Authorization: `Bearer ${token}`,
                Accept: 'application/json',
            },
        })
        if (!response.ok) {
            await response.body?.cancel()
            throw new AuthError(response.status)
        }
        const content = await response.text()
        return content ? JSON.parse(content) : null
    } catch (err) {
        if (err instanceof AuthError) throw err
        throw new AuthError(502)
    }
}

function protectedRoute<Params = Record<string, string>>(
    operation: string,
    handler: AuthHandler<Params>
) {
    return async (req: Request<Params>, res: Response) => {
        const config = configuration()
        const authorization = req.get('authorization') || ''
        const token = /^Bearer /i.test(authorization)
            ? authorization.slice(7).trim()
            : ''
        const sendAsUser: SendAsUser = (method, path, query) =>
            send(config, token, method, path, query)
        let user
        try {
            if (!token) throw new AuthError(401)
            user = await sendAsUser('GET', '/user')
            if (!isObject(user) || !text(user, 'id').trim())
                throw new AuthError(401)
        } catch (err) {
            const status = err.status
            return error(
                res,
                [401, 403].includes(status)
                    ? 401
                    : [429, 503].includes(status)
                      ? status
                      : 502,
                'Authentication failed',
                'Unable to validate Supabase user token'
            )
        }
        try {
            return await handler(req, res, user as AuthUser, sendAsUser)
        } catch (err) {
            const status =
                err instanceof AuthError && err.status < 500 ? err.status : 502
            return error(
                res,
                status,
                operation,
                'Supabase Auth could not complete the operation'
            )
        }
    }
}

const identities = (user: AuthUser): unknown[] =>
    Array.isArray(user.identities) ? user.identities : []

router.use((req: Request, res: Response, next: NextFunction) => {
    res.set('Cache-Control', 'no-store')
    next()
})
router.use(express.json())
router.use(
    (
        err: { type?: string },
        req: Request,
        res: Response,
        next: NextFunction
    ) => {
        if (err.type === 'entity.parse.failed')
            return validationError(res, 'Invalid JSON body')
        return next(err)
    }
)

router.get('/config', (req: Request, res: Response) => {
    const { configured, hasUrl, hasAnonKey } = configuration()
    return res.json({ configured, hasUrl, hasAnonKey })
})

function login(req: Request<{ provider?: string }>, res: Response) {
    const body = req.method === 'POST' ? (req.body ?? {}) : {}
    if (!isObject(body)) return validationError(res, 'Invalid JSON body')
    const provider = (
        req.params.provider ??
        (req.method === 'POST'
            ? text(body, 'provider')
            : text(req.query, 'provider'))
    )
        .trim()
        .toLowerCase()
    if (!provider)
        return validationError(
            res,
            'provider is required, e.g. github, google, gitlab'
        )
    const config = configuration()
    if (!config.configured) return configurationError(res)

    const base =
        process.env.SUPABASE_DEFAULT_REDIRECT ?? requestOrigin(req) ?? ''
    const redirect =
        text(body, 'redirectTo') ||
        text(req.query, 'redirectTo') ||
        base.replace(/\/+$/, '') + callbackPath
    const origins = allowedOrigins(req)
    const target = safeRedirect(redirect, req, origins)
    if (!target)
        return validationError(res, 'redirectTo is not an allowed redirect URL')
    const next = text(body, 'next') || text(req.query, 'next')
    if (next) {
        if (!safeRedirect(next, req, origins))
            return validationError(res, 'next is not an allowed redirect URL')
        if (
            target.pathname === callbackPath &&
            ![...target.searchParams.keys()].some(
                (key) => key.toLowerCase() === 'next'
            )
        ) {
            target.searchParams.append('next', next)
        }
    }
    const redirectTo = target.href
    const redirectUrl = supabaseUrl(config, '/authorize', {
        provider,
        redirect_to: redirectTo,
    }).href
    return req.method === 'GET' || /text\/html/i.test(req.get('accept') || '')
        ? res.redirect(302, redirectUrl)
        : res.json({
              message: 'OAuth login initiated',
              provider,
              redirectUrl,
              redirectTo,
          })
}

router.get('/login', login)
router.get('/login/:provider', login)
router.post('/login', login)

router.post(
    '/logout',
    protectedRoute('Logout failed', async (req, res, user, sendAsUser) => {
        await sendAsUser('POST', '/logout', { scope: 'global' })
        return res.json({
            message: 'Logout successful',
            user: { id: user.id, email: user.email ?? null },
        })
    })
)

router.get(
    '/me',
    protectedRoute('Authentication failed', (req, res, user) => {
        return res.json({ user, linkedAccounts: identities(user) })
    })
)

router.get(
    '/linked-accounts',
    protectedRoute('Authentication failed', (req, res, user) => {
        const accounts = identities(user)
        return res.json({ count: accounts.length, accounts })
    })
)

router.post(
    '/link-account',
    protectedRoute(
        'Identity linking failed',
        async (req, res, user, sendAsUser) => {
            const body = req.body ?? {}
            if (!isObject(body))
                return validationError(res, 'Invalid JSON body')
            if (
                Object.keys(body).some(
                    (key) => key !== 'provider' && key !== 'redirectTo'
                )
            ) {
                return validationError(
                    res,
                    'Only provider and redirectTo are accepted; identities are managed by Supabase'
                )
            }
            const provider = text(body, 'provider').trim().toLowerCase()
            if (!/^[a-z][a-z0-9:_-]*$/.test(provider))
                return validationError(
                    res,
                    'A Supabase OAuth provider is required'
                )
            const query: Record<string, string> = {
                provider,
                skip_http_redirect: 'true',
            }
            if (Object.hasOwn(body, 'redirectTo')) {
                const target =
                    typeof body.redirectTo === 'string' &&
                    safeRedirect(body.redirectTo, req)
                if (!target)
                    return validationError(
                        res,
                        'redirectTo is not an allowed redirect URL'
                    )
                query.redirect_to = target.href
            }
            const result = await sendAsUser(
                'GET',
                '/user/identities/authorize',
                query
            )
            const redirectUrl = isObject(result) ? text(result, 'url') : ''
            if (parseUrl(redirectUrl)?.protocol !== 'https:') {
                return error(
                    res,
                    502,
                    'Identity linking failed',
                    'Supabase did not return a valid authorization URL'
                )
            }
            return res.json({
                message: 'Identity linking initiated',
                provider,
                redirectUrl,
            })
        }
    )
)

router.delete(
    '/link-account/:accountId',
    protectedRoute<{ accountId: string }>(
        'Identity unlink failed',
        async (req, res, user, sendAsUser) => {
            const { accountId } = req.params
            if (
                accountId.length !== 36 ||
                !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(
                    accountId
                )
            ) {
                return validationError(
                    res,
                    'A Supabase identity_id UUID is required'
                )
            }
            const identity = identities(user).find(
                (item) =>
                    isObject(item) &&
                    text(item, 'identity_id').toLowerCase() ===
                        accountId.toLowerCase()
            )
            if (!identity)
                return error(
                    res,
                    404,
                    'Not found',
                    'Supabase identity was not found for this user'
                )
            await sendAsUser('DELETE', `/user/identities/${accountId}`)
            return res.json({
                message: 'Account unlinked successfully',
                account: identity,
            })
        }
    )
)

router.post('/callback', async (req: Request, res: Response) => {
    const body = req.body ?? {}
    if (!isObject(body)) return validationError(res, 'Invalid JSON body')
    const code = text(body, 'error')
    if (code) {
        let message = text(body, 'error_description') || code
        try {
            message = decodeURIComponent(message)
        } catch {
            /* Keep malformed escapes as received. */
        }
        return res
            .status(401)
            .json({ error: 'Authentication failed', error_code: code, message })
    }
    const token = text(body, 'access_token')
    if (!token) return validationError(res, 'access_token is required')
    const config = configuration()
    if (!config.configured) return configurationError(res)
    let user
    try {
        user = await send(config, token, 'GET', '/user')
    } catch {
        return error(res, 401, 'Invalid token', 'Unable to validate token')
    }
    if (!isObject(user))
        return error(res, 401, 'Invalid token', 'Unable to validate token')
    const session: {
        user: Record<string, unknown>
        access_token: string
        refresh_token?: unknown
    } = { user, access_token: token }
    if (Object.hasOwn(body, 'refresh_token'))
        session.refresh_token = body.refresh_token
    return res.json(session)
})

const callbackHtml = String.raw`<!doctype html>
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
   if (/[\\\p{Cc}]/u.test(value)) throw new Error('Invalid URL');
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
  const callback=new URL(location.href);
  callback.search='';
  callback.hash='';
  history.replaceState(null,'',callback.href);
  let next=payload.next || '';
  if(!next && document.referrer){try{if(new URL(document.referrer).origin===location.origin) next=document.referrer;}catch(_){}}
  finalTarget=safeTarget(next || '/');
  const redirect=delay=>setTimeout(()=>{location.href=finalTarget.href;},delay);
  if(payload.error){statusEl.textContent='Login fehlgeschlagen: '+(payload.error_description || payload.error);loaderEl.style.display='none';redirect(3000);return;}
  if(!payload.access_token){statusEl.textContent='Kein Access-Token gefunden. Leite weiter...';redirect(2000);return;}
  const resp=await fetch(callback.href,{method:'POST',redirect:'error',headers:{'Content-Type':'application/json'},body:JSON.stringify(payload)});
  const json=await resp.json();
  if(!resp.ok){statusEl.textContent='Login fehlgeschlagen: '+(json.message || 'Serverfehler');loaderEl.style.display='none';redirect(3000);return;}
  statusEl.textContent='Login erfolgreich! Leite weiter...';
  if(json.access_token){finalTarget.hash=new URLSearchParams({access_token:json.access_token,refresh_token:json.refresh_token || ''}).toString();}
  redirect(800);
  setTimeout(()=>{loaderEl.style.display='none';const link=document.createElement('a');link.href=finalTarget.href;link.textContent='Zurück zur Website';statusEl.replaceChildren(document.createTextNode('Login erfolgreich! '),link);},3000);
 } catch(err){statusEl.textContent='Fehler bei der Verarbeitung: '+err.message;loaderEl.style.display='none';setTimeout(()=>{location.href=finalTarget.href;},5000);}
})();
</script></body></html>`

router.get('/callback', (req: Request, res: Response) => {
    res.set({
        'Content-Security-Policy':
            "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'",
        'Referrer-Policy': 'no-referrer',
    })
    const origins = JSON.stringify(allowedOrigins(req)).replace(/</g, '\\u003c')
    return res
        .type('html')
        .send(callbackHtml.replace('__ALLOWED_ORIGINS__', () => origins))
})

export = router
