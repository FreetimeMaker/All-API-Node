import express = require('express')
import type { Request, Response, NextFunction } from 'express'
const router = express.Router()
import type { SupabaseClient } from '@supabase/supabase-js'
import type { App, Platform } from '../../lib/luma-metadata'
import { enrichApps } from '../../lib/luma-metadata'
import { createMetadataWebhook } from '../../lib/luma-metadata-webhook'

router.post('/metadata/webhook', createMetadataWebhook())
import {
    getLumaStoreSupabaseClient,
    getLumaStoreAuthenticatedUser,
} from '../../lib/supabase'

interface StoreApp extends App {
    category?: { name?: string }
    platforms?: Platform[]
}
function normalizeApp(app: StoreApp, requestedPlatform: unknown = null) {
    const platforms = Array.isArray(app.platforms)
        ? app.platforms.filter((p) =>
              ['android', 'windows', 'linux'].includes(
                  (p.platform || '').toLowerCase()
              )
          )
        : []
    const selectedPlatform = requestedPlatform
        ? platforms.find(
              (p) =>
                  (p.platform || '').toLowerCase() ===
                  String(requestedPlatform).toLowerCase()
          )
        : platforms.find(
              (p) => (p.platform || '').toLowerCase() === 'android'
          ) ||
          platforms[0] ||
          null

    return {
        ...app,
        category: app.category?.name || null,
        platform: selectedPlatform?.platform || null,

        download_url: selectedPlatform?.download_url || null,
        file_size_mb: selectedPlatform?.file_size_mb ?? null,
        platforms,
    }
}

async function addDownloadCounts(
    client: SupabaseClient,
    apps: App | App[]
): Promise<StoreApp[]> {
    const rows = Array.isArray(apps) ? apps : [apps]
    if (!rows.length) return rows

    // Raw download events are intentionally protected by RLS. Read only the
    // pre-aggregated public metric through the dedicated RPC instead.
    const withCounts = await Promise.all(
        rows.map(async (app) => {
            if (!app?.id) return { ...app, download_count: 0 }
            const { data, error } = await client.rpc(
                'luma_app_download_count',
                {
                    target_app_id: app.id,
                }
            )
            return { ...app, download_count: error ? 0 : Number(data || 0) }
        })
    )
    return withCounts
}

router.get('/apps', async (req: Request, res: Response) => {
    try {
        const client = getLumaStoreSupabaseClient()
        if (!client)
            return res.status(500).json({ error: 'Database connection failed' })

        const { category, platform, search } = req.query

        let query = client.from('store_apps').select(`
            *,
            category:store_categories(name),
            platforms:store_app_platforms(*)
        `)
        query = query.is('archived_at', null)
        if (category) query = query.eq('category_id', category)
        if (search) query = query.ilike('name', `%${search}%`)

        const { data, error } = await query
        if (error) throw error
        const appsWithDownloads = await addDownloadCounts(
            client,
            await enrichApps(client, data || [])
        )
        let result = appsWithDownloads.map((app) =>
            normalizeApp(app, platform || null)
        )
        if (platform) {
            result = result.filter((app) =>
                app.platforms.some(
                    (p) =>
                        (p.platform || '').toLowerCase() ===
                        String(platform).toLowerCase()
                )
            )
        }
        res.json(result)
    } catch (error) {
        res.status(500).json({
            error: 'Failed to fetch apps',
            message: error.message,
        })
    }
})

router.get('/apps/:id', async (req: Request<{ id: string }>, res: Response) => {
    try {
        const client = getLumaStoreSupabaseClient()
        if (!client)
            return res.status(500).json({ error: 'Database connection failed' })
        const { id } = req.params
        const { platform } = req.query

        const { data, error } = await client
            .from('store_apps')
            .select(
                `
            *,
            category:store_categories(*),
            platforms:store_app_platforms(*)
        `
            )
            .eq('id', id)
            .single()
        if (error) throw error
        const [appWithDownloads] = await addDownloadCounts(
            client,
            await enrichApps(client, [data])
        )
        res.json(normalizeApp(appWithDownloads, platform || null))
    } catch (error) {
        res.status(404).json({ error: 'App not found', message: error.message })
    }
})

async function resolveApp(client: SupabaseClient, identifier: string) {
    const isUuid =
        /^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(
            identifier
        )
    const { data, error } = await client
        .from('store_apps')
        .select('id,developer_id')
        .eq(isUuid ? 'id' : 'package_name', identifier)
        .single()
    if (error || !data) throw error || new Error('App not found')
    return data
}

router.get(
    '/developers/:id',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const client = getLumaStoreSupabaseClient()
            if (!client)
                return res
                    .status(500)
                    .json({ error: 'Database connection failed' })
            const { id } = req.params
            const { data: profile, error: profileError } = await client
                .from('luma_developer_profiles')
                .select(
                    'developer_id,display_name,bio,website_url,github_url,gitlab_url,avatar_url,verified'
                )
                .eq('developer_id', id)
                .maybeSingle()
            if (profileError) throw profileError
            const { data: apps, error: appsError } = await client
                .from('store_apps')
                .select(
                    'id,package_name,name,icon_url,short_description,developer_name,version,updated_at'
                )
                .eq('developer_id', id)
                .is('archived_at', null)
                .order('updated_at', { ascending: false })
            if (appsError) throw appsError
            if (!profile && !(apps || []).length)
                return res.status(404).json({ error: 'Developer not found' })
            const { data: funding, error: fundingError } = await client
                .from('luma_developer_funding')
                .select(
                    'donate_url,liberapay,opencollective,bitcoin,litecoin,crypto_addresses'
                )
                .eq('developer_id', id)
                .maybeSingle()
            if (fundingError) throw fundingError
            res.json({
                developer_id: id,
                display_name:
                    profile?.display_name ||
                    apps?.[0]?.developer_name ||
                    'Developer',
                bio: profile?.bio || null,
                website_url: profile?.website_url || null,
                github_url: profile?.github_url || null,
                gitlab_url: profile?.gitlab_url || null,
                avatar_url: profile?.avatar_url || null,
                verified: Boolean(profile?.verified),
                funding: funding
                    ? {
                          donate_url: funding.donate_url || null,
                          liberapay: funding.liberapay || null,
                          opencollective: funding.opencollective || null,
                          crypto_addresses: {
                              ...(funding.crypto_addresses || {}),
                              ...(funding.bitcoin &&
                              !funding.crypto_addresses?.['bitcoin::Bitcoin']
                                  ? { 'bitcoin::Bitcoin': funding.bitcoin }
                                  : {}),
                              ...(funding.litecoin &&
                              !funding.crypto_addresses?.['litecoin::Litecoin']
                                  ? { 'litecoin::Litecoin': funding.litecoin }
                                  : {}),
                          },
                      }
                    : null,
                apps: apps || [],
            })
        } catch (error) {
            res.status(500).json({
                error: 'Failed to fetch developer',
                message: error.message,
            })
        }
    }
)

router.get(
    '/apps/:id/ratings',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const client = getLumaStoreSupabaseClient()
            const app = await resolveApp(client, req.params.id)
            const { data, error } = await client
                .from('store_app_ratings')
                .select('rating')
                .eq('app_id', app.id)
            if (error) throw error
            const ratings = (data || []).map((row) => Number(row.rating))
            res.json({
                app_id: app.id,
                average: ratings.length
                    ? ratings.reduce((sum, value) => sum + value, 0) /
                      ratings.length
                    : 0,
                count: ratings.length,
            })
        } catch (error) {
            res.status(404).json({
                error: 'Ratings not found',
                message: error.message,
            })
        }
    }
)

router.get(
    '/apps/:id/reviews',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const client = getLumaStoreSupabaseClient()
            const app = await resolveApp(client, req.params.id)
            const sort = String(req.query.sort || 'newest').toLowerCase()
            const { data, error } = await client
                .from('store_app_ratings')
                .select('rating,review_text,updated_at')
                .eq('app_id', app.id)
                .not('review_text', 'is', null)
                .order(sort === 'highest' ? 'rating' : 'updated_at', {
                    ascending: sort === 'oldest',
                })
                .limit(100)
            if (error) throw error
            res.json(
                (data || [])
                    .filter(
                        (row) =>
                            typeof row.review_text === 'string' &&
                            row.review_text.trim()
                    )
                    .map((row) => ({
                        rating: Number(row.rating),
                        review_text: row.review_text.trim(),
                        updated_at: row.updated_at,
                    }))
            )
        } catch (error) {
            res.status(404).json({
                error: 'Reviews not found',
                message: error.message,
            })
        }
    }
)

router.get('/favorites/me', async (req: Request, res: Response) => {
    try {
        const { user, token } = await getLumaStoreAuthenticatedUser(req)
        const client = getLumaStoreSupabaseClient(token)
        const { data, error } = await client
            .from('store_saved_apps')
            .select(
                'app_id,created_at,app:store_apps(id,package_name,name,icon_url)'
            )
            .eq('user_id', user.id)
            .order('created_at', { ascending: false })
        if (error) throw error
        res.json(data || [])
    } catch (error) {
        res.status(error.status || 401).json({
            error: 'Authentication required',
            message: error.message,
        })
    }
})

router.get(
    '/apps/:id/favorite/me',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const { user, token } = await getLumaStoreAuthenticatedUser(req)
            const client = getLumaStoreSupabaseClient(token)
            const app = await resolveApp(client, req.params.id)
            const { data, error } = await client
                .from('store_saved_apps')
                .select('app_id')
                .eq('app_id', app.id)
                .eq('user_id', user.id)
                .maybeSingle()
            if (error) throw error
            res.json({ app_id: app.id, favorite: Boolean(data) })
        } catch (error) {
            res.status(error.status || 401).json({
                error: 'Authentication required',
                message: error.message,
            })
        }
    }
)

router.put(
    '/apps/:id/favorite/me',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const { user, token } = await getLumaStoreAuthenticatedUser(req)
            const client = getLumaStoreSupabaseClient(token)
            const app = await resolveApp(client, req.params.id)
            const { data, error } = await client
                .from('store_saved_apps')
                .upsert(
                    { app_id: app.id, user_id: user.id },
                    { onConflict: 'app_id,user_id' }
                )
                .select('app_id,created_at')
                .single()
            if (error) throw error
            res.json({ ...data, favorite: true })
        } catch (error) {
            res.status(error.status || 401).json({
                error: 'Unable to save favorite',
                message: error.message,
            })
        }
    }
)

router.delete(
    '/apps/:id/favorite/me',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const { user, token } = await getLumaStoreAuthenticatedUser(req)
            const client = getLumaStoreSupabaseClient(token)
            const app = await resolveApp(client, req.params.id)
            const { error } = await client
                .from('store_saved_apps')
                .delete()
                .eq('app_id', app.id)
                .eq('user_id', user.id)
            if (error) throw error
            res.status(204).end()
        } catch (error) {
            res.status(error.status || 401).json({
                error: 'Unable to remove favorite',
                message: error.message,
            })
        }
    }
)

router.get('/ratings/me', async (req: Request, res: Response) => {
    try {
        const { user, token } = await getLumaStoreAuthenticatedUser(req)
        const client = getLumaStoreSupabaseClient(token)
        const { data, error } = await client
            .from('store_app_ratings')
            .select(
                'app_id,rating,review_text,updated_at,app:store_apps(id,package_name,name,icon_url)'
            )
            .eq('user_id', user.id)
            .order('updated_at', { ascending: false })
        if (error) throw error
        res.json(data || [])
    } catch (error) {
        res.status(error.status || 401).json({
            error: 'Authentication required',
            message: error.message,
        })
    }
})

router.get(
    '/apps/:id/rating/me',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const { user, token } = await getLumaStoreAuthenticatedUser(req)
            const client = getLumaStoreSupabaseClient(token)
            const app = await resolveApp(client, req.params.id)
            const { data, error } = await client
                .from('store_app_ratings')
                .select('rating,review_text,updated_at')
                .eq('app_id', app.id)
                .eq('user_id', user.id)
                .maybeSingle()
            if (error) throw error
            res.json({
                app_id: app.id,
                rating: data?.rating ?? null,
                review_text: data?.review_text ?? null,
                updated_at: data?.updated_at ?? null,
            })
        } catch (error) {
            res.status(error.status || 401).json({
                error:
                    error.status === 403
                        ? 'Google sign-in required'
                        : 'Authentication required',
                message: error.message,
            })
        }
    }
)

router.put(
    '/apps/:id/rating/me',
    express.json(),
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const rating = Number(req.body?.rating)
            if (!Number.isInteger(rating) || rating < 1 || rating > 5)
                return res.status(400).json({
                    error: 'Invalid rating',
                    message: 'rating must be an integer from 1 to 5',
                })
            const reviewText =
                typeof req.body?.review_text === 'string'
                    ? req.body.review_text.trim()
                    : ''
            if (reviewText.length > 2000)
                return res.status(400).json({
                    error: 'Review too long',
                    message: 'review_text must be 2000 characters or fewer',
                })
            const { user, token } = await getLumaStoreAuthenticatedUser(req)
            const client = getLumaStoreSupabaseClient(token)
            const app = await resolveApp(client, req.params.id)
            if (app.developer_id === user.id)
                return res
                    .status(403)
                    .json({ error: 'Developers cannot rate their own app' })
            const { data, error } = await client
                .from('store_app_ratings')
                .upsert(
                    {
                        app_id: app.id,
                        user_id: user.id,
                        rating,
                        review_text: reviewText || null,
                        updated_at: new Date().toISOString(),
                    },
                    { onConflict: 'app_id,user_id' }
                )
                .select('rating,review_text,updated_at')
                .single()
            if (error) throw error
            res.json({ app_id: app.id, ...data })
        } catch (error) {
            const status = error.status || 401
            res.status(status).json({
                error: status === 403 ? error.message : 'Unable to save rating',
                message: error.message,
            })
        }
    }
)

router.delete(
    '/apps/:id/rating/me',
    async (req: Request<{ id: string }>, res: Response) => {
        try {
            const { user, token } = await getLumaStoreAuthenticatedUser(req)
            const client = getLumaStoreSupabaseClient(token)
            const app = await resolveApp(client, req.params.id)
            const { error } = await client
                .from('store_app_ratings')
                .delete()
                .eq('app_id', app.id)
                .eq('user_id', user.id)
            if (error) throw error
            res.status(204).end()
        } catch (error) {
            res.status(error.status || 401).json({
                error:
                    error.status === 403
                        ? 'Google sign-in required'
                        : 'Unable to delete rating',
                message: error.message,
            })
        }
    }
)

function trackedSource(value: unknown) {
    const url = new URL(String(value || '').trim())
    if (url.protocol !== 'https:') throw new Error('Source URL must use HTTPS')
    const parts = url.pathname.split('/').filter(Boolean)
    if (url.hostname === 'github.com' && parts.length >= 2)
        return {
            provider: 'github',
            owner: parts[0],
            repo: parts[1].replace(/\.git$/i, ''),
        }
    if (url.hostname === 'gitlab.com' && parts.length >= 2)
        return {
            provider: 'gitlab',
            project: parts.join('/').replace(/\.git$/i, ''),
        }
    if (url.hostname === 'codeberg.org' && parts.length >= 2)
        return {
            provider: 'codeberg',
            owner: parts[0],
            repo: parts[1].replace(/\.git$/i, ''),
        }
    return { provider: 'direct', url: url.toString() }
}

function assetPlatform(name: unknown) {
    const value = String(name || '').toLowerCase()
    if (value.endsWith('.apk')) return 'Android'

    return 'Other'
}

async function fetchJson(
    url: string,
    headers: Record<string, string> = {}
): Promise<Release> {
    const response = await fetch(url, {
        headers: {
            Accept: 'application/json',
            'User-Agent': 'Luma-Store-All-API',
            ...headers,
        },
    })
    if (!response.ok)
        throw Object.assign(new Error('Unable to resolve release source'), {
            status: response.status,
        })
    return response.json()
}

interface ReleaseAsset {
    name?: string
    url?: string
    direct_asset_url?: string
    browser_download_url?: string
    size?: number
}
interface Release {
    tag_name?: string
    name?: string
    published_at?: string
    released_at?: string
    created_at?: string
    assets?: ReleaseAsset[] & { links?: ReleaseAsset[] }
}

router.get('/sources/resolve', async (req: Request, res: Response) => {
    try {
        const sourceUrl = String(req.query.url || '').trim()
        if (!sourceUrl)
            return res.status(400).json({ error: 'url is required' })
        const source = trackedSource(sourceUrl)
        const provider = String(req.get('x-vcs-provider') || '').toLowerCase()
        const providerToken = String(req.get('authorization') || '').startsWith(
            'Bearer '
        )
            ? String(req.get('authorization')).slice(7).trim()
            : ''
        const authHeaders =
            providerToken &&
            (provider === source.provider ||
                (provider === 'custom:codeberg' &&
                    source.provider === 'codeberg'))
                ? { Authorization: 'Bearer ' + providerToken }
                : {}
        let version = null,
            publishedAt = null,
            title = null,
            assets = []

        if (source.provider === 'github') {
            const release = await fetchJson(
                'https://api.github.com/repos/' +
                    encodeURIComponent(source.owner) +
                    '/' +
                    encodeURIComponent(source.repo) +
                    '/releases/latest',
                authHeaders
            )
            version = release.tag_name || release.name || null
            title = release.name || version
            publishedAt = release.published_at || null
            assets = (release.assets || []).map((a) => ({
                name: a.name,
                download_url: a.browser_download_url,
                size: a.size || null,
                platform: assetPlatform(a.name),
            }))
        } else if (source.provider === 'gitlab') {
            const release = await fetchJson(
                'https://gitlab.com/api/v4/projects/' +
                    encodeURIComponent(source.project) +
                    '/releases/permalink/latest',
                authHeaders
            )
            version = release.tag_name || release.name || null
            title = release.name || version
            publishedAt = release.released_at || release.created_at || null
            const links = release.assets?.links || []
            assets = links.map((a) => ({
                name: a.name || a.url,
                download_url: a.direct_asset_url || a.url,
                size: null,
                platform: assetPlatform(a.name || a.url),
            }))
        } else if (source.provider === 'codeberg') {
            const release = await fetchJson(
                'https://codeberg.org/api/v1/repos/' +
                    encodeURIComponent(source.owner) +
                    '/' +
                    encodeURIComponent(source.repo) +
                    '/releases/latest',
                authHeaders
            )
            version = release.tag_name || release.name || null
            title = release.name || version
            publishedAt = release.published_at || release.created_at || null
            assets = (release.assets || []).map((a) => ({
                name: a.name,
                download_url: a.browser_download_url,
                size: a.size || null,
                platform: assetPlatform(a.name),
            }))
        } else {
            const parsed = new URL(source.url)
            const name = decodeURIComponent(
                parsed.pathname.split('/').filter(Boolean).pop() || 'Download'
            )
            assets = [
                {
                    name,
                    download_url: source.url,
                    size: null,
                    platform: assetPlatform(name),
                },
            ]
        }

        assets = assets.filter((a) => a.platform === 'Android')
        const requestedPlatform = String(req.query.platform || '')
            .trim()
            .toLowerCase()
        if (requestedPlatform)
            assets = assets.filter(
                (a) => a.platform.toLowerCase() === requestedPlatform
            )
        res.json({
            source_url: sourceUrl,
            provider: source.provider,
            version,
            title,
            published_at: publishedAt,
            assets,
        })
    } catch (error) {
        res.status(error.status === 404 ? 404 : 400).json({
            error: 'Unable to resolve source',
            message: error.message,
        })
    }
})

export = router
