const assert = require('node:assert/strict')
const { once } = require('node:events')
const test = require('node:test')
const express = require('express')
const { publicCache } = require('./public-cache')

test('only successful public JSON reads are advertised to the Vercel CDN', async () => {
    const app = express()
    const api = express.Router()
    api.use(publicCache)
    api.get('/v2/lumastore/games', (req, res) => {
        if (req.query.fail) res.status(404)
        if (req.query.private) res.set('Cache-Control', 'private')
        if (req.query.cookie) res.cookie('session', 'test')
        res.json({ platform: req.query.platform ?? null })
    })
    api.get('/v2/lumastore/apps/:id/rating/me', (_req, res) => res.json({}))
    api.post('/v2/lumastore/games', (_req, res) => res.status(201).json({}))
    app.use('/api', api)
    app.use(api)
    const server = app.listen(0, '127.0.0.1')
    await once(server, 'listening')
    const get = (path, options) =>
        fetch(`http://127.0.0.1:${server.address().port}${path}`, options)
    const route = '/v2/lumastore/games'
    try {
        for (const prefix of ['', '/api']) {
            const response = await get(prefix + route + '?platform=mobile')
            assert.equal(
                response.headers.get('cache-control'),
                'public, max-age=15'
            )
            assert.equal(
                response.headers.get('vercel-cdn-cache-control'),
                'public, s-maxage=60'
            )
            assert.deepEqual(await response.json(), { platform: 'mobile' })
        }
        for (const suffix of ['?fail=1', '?private=1', '?cookie=1']) {
            const response = await get(route + suffix)
            assert.equal(
                response.headers.get('vercel-cdn-cache-control'),
                'no-store'
            )
        }
        const signed = await get(route, {
            headers: { Authorization: 'Bearer test' },
        })
        assert.equal(signed.headers.get('vercel-cdn-cache-control'), 'no-store')
        assert.equal(
            (await get('/v2/lumastore/apps/app/rating/me')).headers.get(
                'vercel-cdn-cache-control'
            ),
            null
        )
        assert.equal(
            (await get(route, { method: 'POST' })).headers.get(
                'vercel-cdn-cache-control'
            ),
            null
        )
    } finally {
        server.close()
        await once(server, 'close')
    }
})
