import express = require('express')
import type { Request, Response, NextFunction } from 'express'
import { isIP } from 'node:net'
interface GameInput {
    title: string
    description: string
    instructions: string
    category: string
    platform: string
    status: string
    play_url: string | null
    download_url: string | null
    cover_url: string | null
    source_url: string | null
    developer_id?: string
}
type GameValidation = { data?: GameInput; errors?: Record<string, string> }
import {
    getLumaStoreSupabaseClient,
    getLumaStoreAuthenticatedUser,
} from '../../lib/supabase'

const router = express.Router()
const lumaUrl =
    process.env.LUMASTORE_SUPABASE_URL ||
    'https://ndlaevedujqxhygbyxfh.supabase.co'
const columns =
    'id,developer_id,title,description,instructions,category,platform,play_url,download_url,cover_url,source_url,status,created_at,updated_at'
const categories = new Set([
    'arcade',
    'puzzle',
    'action',
    'strategy',
    'sports',
    'other',
])
const platforms = new Set(['browser', 'mobile', 'desktop'])
const urlFields = ['play_url', 'download_url', 'cover_url', 'source_url']
const editable = new Set([
    'id',
    'title',
    'description',
    'instructions',
    'category',
    'platform',
    'status',
    ...urlFields,
])
const control = /\p{Cc}/u
const trim = (text: string): string =>
    text.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, '')
const gameId = (id: unknown): id is string =>
    typeof id === 'string' &&
    id.length === 36 &&
    /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)
const error = (res: Response, status: number, message: string) =>
    res.status(status).json({ error: message })

function configured(key: string | undefined) {
    try {
        const url = new URL(lumaUrl)
        return (
            Boolean(key?.trim()) &&
            (url.protocol === 'https:' ||
                (url.protocol === 'http:' &&
                    /^(?:localhost|127\.[\d.]+|\[::1\])$/.test(url.hostname)))
        )
    } catch {
        return false
    }
}

function catalog() {
    if (
        !configured(process.env.LUMASTORE_SUPABASE_PUBLISHABLE_KEY || 'default')
    )
        return null
    return getLumaStoreSupabaseClient()
}

function validateUrl(value: unknown, requestOrigin: string): string | null {
    if (
        typeof value !== 'string' ||
        value.length > 2048 ||
        !/^https:\/\/[^/?#]/.test(value) ||
        /[\p{White_Space}\p{Cc}\\]/u.test(value)
    )
        return null
    let url
    try {
        url = new URL(value)
    } catch {
        return null
    }
    const host = url.hostname
    const labels = host.split('.')
    if (
        url.username ||
        url.password ||
        url.port ||
        host.length > 253 ||
        labels.length < 2 ||
        isIP(host) ||
        labels.some(
            (label) => !/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label)
        ) ||
        !/^[a-z]{2,63}$/.test(labels.at(-1)) ||
        /(?:^|\.)(localhost|local|internal|intranet|lan|home|test|invalid|example|onion|arpa)$/.test(
            host
        ) ||
        /(?:^|\.)(example\.(com|net|org)|localtest\.me|lvh\.me|nip\.io|sslip\.io)$/.test(
            host
        )
    )
        return null
    try {
        if (url.origin === new URL(requestOrigin).origin) return null
    } catch {
        // An invalid request origin cannot match a game URL.
    }
    return url.href
}

function validateInput(
    raw: Record<string, any>,
    origin: string
): GameValidation {
    if (!raw || typeof raw !== 'object' || Array.isArray(raw)) {
        return { errors: { input: 'Expected a game object.' } }
    }
    const errors = Object.create(null)
    for (const field of Object.keys(raw)) {
        if (!editable.has(field)) errors[field] = 'Unknown or read-only field.'
    }
    if (Object.hasOwn(raw, 'id') && !gameId(raw.id))
        errors.id = 'Expected a UUID.'
    function text(field, max) {
        const value = typeof raw[field] === 'string' ? trim(raw[field]) : ''
        if (!value || [...value].length > max || value.includes('\0')) {
            errors[field] = `Required; maximum ${max} characters.`
        }
        return value
    }
    const title = text('title', 120)
    const description = text('description', 5000)
    const instructions = text('instructions', 5000)
    const { category, status } = raw
    const platform = Object.hasOwn(raw, 'platform') ? raw.platform : 'browser'
    if (!categories.has(category)) errors.category = 'Invalid category.'
    if (status !== 'draft' && status !== 'published')
        errors.status = 'Expected draft or published.'
    if (!platforms.has(platform)) errors.platform = 'Invalid platform.'
    function url(field) {
        if (raw[field] == null || raw[field] === '') return null
        const value = validateUrl(raw[field], origin)
        if (value === null)
            errors[field] = 'Expected a public HTTPS URL or null.'
        return value
    }
    const play_url = url('play_url')
    const download_url = url('download_url')
    if (platform === 'browser') {
        if (play_url === null)
            errors.play_url = 'A public HTTPS play URL is required.'
        if (download_url !== null)
            errors.download_url = 'Browser games use a play URL only.'
    } else if (platform === 'mobile' || platform === 'desktop') {
        if (play_url !== null)
            errors.play_url = 'Native games use a download URL only.'
        if (status === 'published' && download_url === null) {
            errors.download_url =
                'A public HTTPS download URL is required to publish.'
        }
    }
    const cover_url = url('cover_url')
    const source_url = url('source_url')
    if (Object.keys(errors).length) return { errors }
    return {
        data: {
            title,
            description,
            instructions,
            category,
            platform,
            status,
            play_url,
            download_url,
            cover_url,
            source_url,
        },
    }
}

function searchFilter(search: string) {
    // Escape LIKE metacharacters first, then quote the PostgREST filter literal.
    const like = `%${search.replace(/[\\%_]/g, '\\$&')}%`
    const literal = `"${like.replace(/[\\"]/g, '\\$&')}"`
    return `title.ilike.${literal},description.ilike.${literal}`
}

router.use((req: Request, res: Response, next: NextFunction) => {
    if (req.method !== 'GET') res.set('Cache-Control', 'no-store')
    next()
})

router.get('/', async (req: Request, res: Response) => {
    const query = new Map<string, string>()
    const start = req.url.indexOf('?')
    if (start !== -1) {
        for (const [key, value] of new URLSearchParams(
            req.url.slice(start + 1)
        )) {
            const name = key.toLowerCase()
            query.set(
                name,
                query.has(name) ? `${query.get(name)},${value}` : value
            )
        }
    }
    const id = query.get('id')
    const platform = query.get('platform')
    const category = query.get('category')
    const search = trim(query.get('search') ?? '')
    if (id !== undefined && !gameId(id))
        return error(res, 400, 'Invalid game id.')
    if (platform !== undefined && !platforms.has(platform))
        return error(res, 400, 'Invalid game platform.')
    if (category !== undefined && !categories.has(category))
        return error(res, 400, 'Invalid game category.')
    if ([...search].length > 200 || control.test(search))
        return error(res, 400, 'Invalid game search.')
    const limit = query.get('limit') ?? '100'
    const offset = query.get('offset') ?? '0'
    const digits = (value) => value.length > 0 && !/[^0-9]/.test(value)
    if (!digits(limit) || +limit < 1 || +limit > 100)
        return error(res, 400, 'Limit must be between 1 and 100.')
    if (!digits(offset) || +offset > 2147483647)
        return error(res, 400, 'Offset must be a nonnegative integer.')
    try {
        const client = catalog()
        if (!client) return error(res, 503, 'Game catalog is not configured.')
        let rows = client
            .from('games')
            .select(columns)
            .eq('status', 'published')
        if (id) rows = rows.eq('id', id)
        if (platform) rows = rows.eq('platform', platform)
        if (category) rows = rows.eq('category', category)
        if (search) rows = rows.or(searchFilter(search))
        const { data, error: failure } = await rows
            .order('created_at', { ascending: false })
            .order('id', { ascending: true })
            .range(+offset, +offset + +limit - 1)
        if (failure || !Array.isArray(data))
            throw new Error('Expected game rows')
        return res.json({ games: data })
    } catch {
        return error(res, 500, 'Unable to load games.')
    }
})

router.get('/:id', async (req: Request, res: Response) => {
    if (!gameId(req.params.id)) return error(res, 400, 'Invalid game id.')
    try {
        const client = catalog()
        if (!client) return error(res, 503, 'Game catalog is not configured.')
        const { data, error: failure } = await client
            .from('games')
            .select(columns)
            .eq('id', req.params.id)
            .eq('status', 'published')
            .limit(1)
        if (failure || !Array.isArray(data))
            throw new Error('Expected game rows')
        return data.length === 1
            ? res.json({ game: data[0] })
            : error(res, 404, 'Game not found.')
    } catch {
        return error(res, 500, 'Unable to load game.')
    }
})

const readBody = express.text({ type: () => true, limit: 30_000_000 })

router.post('/', async (req: Request, res: Response) => {
    let owner
    try {
        const authorization = req.headers.authorization || ''
        const { user } = await getLumaStoreAuthenticatedUser({
            headers: {
                authorization: authorization.replace(/^bearer /i, 'Bearer '),
            },
        })
        owner = user.id
        if (typeof owner !== 'string' || !owner.trim())
            throw new Error('Missing user id')
    } catch {
        return error(res, 401, 'Invalid or expired session.')
    }
    const key = process.env.LUMASTORE_SUPABASE_SERVICE_ROLE_KEY
    if (!configured(key))
        return error(res, 503, 'Game publishing is not configured.')
    const alreadyParsed = req.body !== undefined
    const save = async (parseError?: { status?: number }) => {
        let input
        try {
            if (parseError)
                return error(
                    res,
                    parseError.status === 413 ? 413 : 400,
                    parseError.status === 413
                        ? 'Game input is too large.'
                        : 'Invalid JSON.'
                )
            if (alreadyParsed) {
                input = req.body
            } else {
                if (typeof req.body !== 'string')
                    throw new Error('Missing JSON body')
                input = JSON.parse(req.body)
            }
        } catch {
            return error(res, 400, 'Invalid JSON.')
        }
        const { data, errors } = validateInput(
            input,
            `${req.protocol}://${req.get('host')}`
        )
        if (!data)
            return res
                .status(400)
                .json({ error: 'Invalid game input.', errors })
        const id = input.id
        try {
            const params = new URLSearchParams({ select: columns })
            if (id) {
                params.set('id', `eq.${id}`)
                params.set('developer_id', `eq.${owner}`)
            } else {
                data.developer_id = owner
            }
            const headers: Record<string, string> = {
                apikey: key,
                'Content-Type': 'application/json',
                Prefer: 'return=representation',
            }
            // Supabase secret API keys are not bearer JWTs.
            if (key.startsWith('eyJ')) headers.Authorization = `Bearer ${key}`
            const response = await fetch(
                `${lumaUrl.replace(/\/+$/, '')}/rest/v1/games?${params}`,
                {
                    method: id ? 'PATCH' : 'POST',
                    headers,
                    body: JSON.stringify(data),
                    redirect: 'error',
                }
            )
            if (!response.ok) throw new Error('Game write failed')
            const rows = await response.json()
            if (!Array.isArray(rows) || rows.length > 1)
                throw new Error('Expected one saved game row')
            if (!rows.length) return error(res, 404, 'Game not found.')
            return res.status(id ? 200 : 201).json({ game: rows[0] })
        } catch {
            return error(res, 500, 'Unable to save game.')
        }
    }
    return alreadyParsed ? save() : readBody(req, res, save)
})

export = router
