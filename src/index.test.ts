import assert from 'node:assert/strict'
import { once } from 'node:events'
import type { AddressInfo } from 'node:net'
import { test } from 'node:test'
import app = require('./index')

test('compiled Express entry preserves health aliases, discovery and static assets', async () => {
    const server = app.listen(0, '127.0.0.1')
    try {
        await once(server, 'listening')
        const { port } = server.address() as AddressInfo
        const base = `http://127.0.0.1:${port}`
        for (const path of ['/v2/health', '/api/v2/health']) {
            const response = await fetch(`${base}${path}`)
            assert.equal(response.status, 200)
            assert.deepEqual(await response.json(), { status: 'ok' })
        }
        const discovery = await fetch(`${base}/api`)
        assert.equal(discovery.status, 200)
        assert.equal(
            (await discovery.json()).message,
            'Welcome to the All API!'
        )

        const image = await fetch(`${base}/assets/first.png`)
        assert.equal(image.status, 200)
        assert.equal(image.headers.get('content-type'), 'image/png')
        assert.ok((await image.arrayBuffer()).byteLength > 0)
    } finally {
        await new Promise<void>((resolve, reject) => {
            server.close((error) => (error ? reject(error) : resolve()))
            server.closeAllConnections()
        })
    }
})
