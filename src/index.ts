require('dotenv').config({ quiet: true })
import express = require('express')
import cors = require('cors')
import helmet from 'helmet'
import path from 'node:path'
import type { ErrorRequestHandler } from 'express'
const { version } = require('../package.json')

const app = express()
app.disable('x-powered-by')
const proxies = (process.env.TRUSTED_PROXIES || '')
    .split(',')
    .map((value) => value.trim())
    .filter(Boolean)
if (proxies.length) app.set('trust proxy', proxies)

app.use(helmet())
app.use(cors())
app.use('/assets', express.static(path.join(__dirname, 'assets')))

const api = express.Router()
api.use(require('./lib/public-cache').publicCache)
api.use('/v2/lumastore/games', require('./v2/lumastore/games'))
api.use('/v2/lumastore/metadata/webhook', express.json({ limit: '5mb' }))
api.use(express.json({ limit: '100kb' }))

api.get('/', (req, res) => {
    res.json({
        message: 'Welcome to the All API!',
        api: {
            version,
            'old v1 endpoints': {
                'cross endpoints': {
                    health: '/v1/health',
                    login: '/v1/auth/login',
                    logout: '/v1/auth/logout',
                },
                'Wallora endpoints': {
                    wallpapers: '/v1/wallora/wallpapers',
                },
            },
            'v2 endpoints': {
                'cross endpoints': {
                    health: '/v2/health',
                    login: '/v2/auth/login',
                    logout: '/v2/auth/logout',
                },
                'Wallora endpoints': {
                    wallpapers: '/v2/wallora/wallpapers',
                },
                'Luma Store endpoints': {
                    apps: '/v2/lumastore/apps',
                    games: '/v2/lumastore/games',
                    metadataWebhook: '/v2/lumastore/metadata/webhook',
                    appDetails: '/v2/lumastore/apps/:id',
                    ratings: '/v2/lumastore/apps/:id/ratings',
                    myRating: '/v2/lumastore/apps/:id/rating/me',
                    setMyRating: 'PUT /v2/lumastore/apps/:id/rating/me',
                    deleteMyRating: 'DELETE /v2/lumastore/apps/:id/rating/me',
                },
                'MD-Blog endpoints': {
                    posts: '/blog/posts',
                    postDetails: '/blog/posts/:slug',
                    categories: '/blog/categories',
                },
            },
        },
    })
})

api.get('/v2/health', (req, res) => {
    res.json({ status: 'ok' })
})

api.use('/v1', require('./v1'))
api.use('/v2', require('./v2'))
app.use('/api', api)
app.use(api)
const handleError: ErrorRequestHandler = (error, _req, res, next) => {
    if (res.headersSent) return next(error)
    if (error.type === 'entity.parse.failed')
        return res.status(400).json({ error: 'Invalid request' })
    if (error.type === 'entity.too.large')
        return res.status(413).json({ error: 'Request body too large' })
    console.error('Unhandled API error:', error.name)
    res.status(500).json({ error: 'Request failed' })
}
app.use(handleError)

if (require.main === module) {
    const port = Number(process.env.PORT || 3000)
    if (!Number.isInteger(port) || port < 1 || port > 65535)
        throw new Error('PORT must be a valid TCP port')
    app.listen(port, '0.0.0.0', () =>
        console.log(`Server läuft auf Port ${port}`)
    )
}

export = app
