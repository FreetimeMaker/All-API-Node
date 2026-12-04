import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { test } from 'node:test'
import { runInNewContext } from 'node:vm'

const source = readFileSync(new URL('./games.js', import.meta.url), 'utf8')
const require = createRequire(import.meta.url)
const id = '9ae05eef-c057-4da3-91e7-9b9be8aa638c'
const owner = '2ac869d1-ab24-485c-91ec-bd07ed6d9301'
const input = {
    title: ' Demo ',
    description: 'Description',
    instructions: 'Instructions',
    category: 'arcade',
    status: 'published',
    play_url: 'https://GAMES.PUBLICSITE.com:443/play',
}

function fixture({
    authorized = true,
    key = 'sb_secret_test',
    rows = [{ id }],
} = {}) {
    const calls = []
    const handlers = new Map()
    const router = {
        use(fn) {
            this.middleware = fn
        },
        get(path, fn) {
            handlers.set(`GET ${path}`, fn)
        },
        post(path, fn) {
            handlers.set(`POST ${path}`, fn)
        },
    }
    const express = {
        Router: () => router,
        text: () => (req, res, next) => {
            calls.push(['parse'])
            req.body = req.raw
            return next()
        },
    }
    const query = {
        then(resolve) {
            return resolve({ data: rows })
        },
    }
    for (const method of [
        'from',
        'select',
        'eq',
        'or',
        'order',
        'range',
        'limit',
    ]) {
        query[method] = (...args) => {
            calls.push([method, ...args])
            return query
        }
    }
    const supabase = {
        getLumaStoreSupabaseClient: () => query,
        async getLumaStoreAuthenticatedUser(req) {
            calls.push(['auth', req.headers.authorization])
            if (!authorized) throw new Error('expired')
            return { user: { id: owner } }
        },
    }
    const module = { exports: {} }
    runInNewContext(source, {
        module,
        URL,
        URLSearchParams,
        require: (name) =>
            name === 'express'
                ? express
                : name === '../../lib/supabase'
                  ? supabase
                  : require(name),
        process: {
            env: {
                LUMASTORE_SUPABASE_URL: 'https://luma.supabase.co',
                LUMASTORE_SUPABASE_SERVICE_ROLE_KEY: key,
                SUPABASE_SERVICE_ROLE_KEY: 'generic-not-for-luma',
            },
        },
        async fetch(url, options) {
            calls.push(['write', new URL(url), options])
            return { ok: true, json: async () => rows }
        },
    })
    assert.equal(module.exports, router)
    async function request(
        method,
        path,
        { url = path, body, raw, params = {} } = {}
    ) {
        const req = {
            url,
            body,
            raw,
            params,
            protocol: 'https',
            get: () => 'api.publicsite.com',
            headers: { authorization: 'bEaReR token' },
        }
        const res = {
            code: 200,
            headers: {},
            set(name, value) {
                this.headers[name] = value
            },
            status(code) {
                this.code = code
                return this
            },
            json(value) {
                this.payload = JSON.parse(JSON.stringify(value))
                return this
            },
        }
        router.middleware(req, res, () => {})
        await handlers.get(`${method} ${path}`)(req, res)
        assert.equal(res.headers['Cache-Control'], 'no-store')
        return res
    }
    return { request, calls }
}

test('catalog limits reads to published games and quotes search literals', async () => {
    const { request, calls } = fixture()
    const search = encodeURIComponent('a%,)"_')
    const res = await request('GET', '/', {
        url: `/?Platform=browser&limit=2&offset=3&search=${search}`,
    })
    assert.deepEqual(res.payload, { games: [{ id }] })
    assert.ok(
        calls.some(
            ([method, field, value]) =>
                method === 'eq' && field === 'status' && value === 'published'
        )
    )
    const literal = String.raw`"%a\\%,)\"\\_%"`
    assert.deepEqual(
        calls.find(([method]) => method === 'or'),
        ['or', `title.ilike.${literal},description.ilike.${literal}`]
    )
    assert.deepEqual(calls.at(-1), ['range', 3, 4])
})

test('invalid list inputs fail before database access; missing details return 404', async () => {
    const { request, calls } = fixture({ rows: [] })
    for (const query of [
        'id=bad',
        'platform=Browser',
        'category=',
        'limit=1&LIMIT=2',
        'offset=2147483648',
        'search=a%00b',
    ]) {
        assert.equal(
            (await request('GET', '/', { url: `/?${query}` })).code,
            400
        )
    }
    assert.deepEqual(calls, [])
    const detail = await request('GET', '/:id', { params: { id } })
    assert.equal(detail.code, 404)
    assert.ok(
        calls.some(
            ([method, field, value]) =>
                method === 'eq' && field === 'status' && value === 'published'
        )
    )
})

test('save verifies Luma auth and dedicated configuration before parsing', async () => {
    const unauthenticated = fixture({ authorized: false })
    assert.equal(
        (await unauthenticated.request('POST', '/', { raw: '{' })).code,
        401
    )
    assert.deepEqual(unauthenticated.calls, [['auth', 'Bearer token']])
    const unconfigured = fixture({ key: '' })
    assert.equal(
        (await unconfigured.request('POST', '/', { raw: '{' })).code,
        503
    )
    assert.deepEqual(unconfigured.calls, [['auth', 'Bearer token']])
    const configured = fixture()
    assert.deepEqual(
        (await configured.request('POST', '/', { raw: '{' })).payload,
        { error: 'Invalid JSON.' }
    )
    assert.deepEqual(
        (await configured.request('POST', '/', { raw: 'null' })).payload.errors,
        { input: 'Expected a game object.' }
    )
})

test('save rejects read-only fields, invalid public URLs, and conflicting platform input', async () => {
    const { request, calls } = fixture()
    const res = await request('POST', '/', {
        body: {
            ...input,
            platform: 'desktop',
            developer_id: owner,
            download_url: 'https://hidden.nip.io/file',
            cover_url: 'https://api.publicsite.com/a',
        },
    })
    assert.equal(res.code, 400)
    assert.deepEqual(res.payload.errors, {
        developer_id: 'Unknown or read-only field.',
        play_url: 'Native games use a download URL only.',
        download_url: 'A public HTTPS download URL is required to publish.',
        cover_url: 'Expected a public HTTPS URL or null.',
    })
    assert.ok(!calls.some(([method]) => method === 'write'))
})

test('inserts use the verified owner; updates match both id and owner', async () => {
    for (const editing of [false, true]) {
        const { request, calls } = fixture()
        const res = await request('POST', '/', {
            raw: JSON.stringify(editing ? { ...input, id } : input),
        })
        assert.equal(res.code, editing ? 200 : 201)
        const [, url, options] = calls.find(([method]) => method === 'write')
        assert.equal(url.origin, 'https://luma.supabase.co')
        assert.equal(url.pathname, '/rest/v1/games')
        assert.equal(url.searchParams.get('id'), editing ? `eq.${id}` : null)
        assert.equal(
            url.searchParams.get('developer_id'),
            editing ? `eq.${owner}` : null
        )
        assert.equal(options.method, editing ? 'PATCH' : 'POST')
        assert.equal(options.headers.apikey, 'sb_secret_test')
        assert.equal(options.headers.Authorization, undefined)
        const data = JSON.parse(options.body)
        assert.equal(data.developer_id, editing ? undefined : owner)
        assert.equal(data.id, undefined)
        assert.equal(data.title, 'Demo')
        assert.equal(data.platform, 'browser')
        assert.equal(data.play_url, 'https://games.publicsite.com/play')
        assert.equal(data.download_url, null)
    }
})

test('a scoped update with no matching row returns 404', async () => {
    const { request } = fixture({ rows: [] })
    assert.equal(
        (await request('POST', '/', { body: { ...input, id } })).code,
        404
    )
})
