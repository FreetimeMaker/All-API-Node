import express = require('express')
import type { Request, Response, NextFunction } from 'express'
const router = express.Router()
const health = require('./health/health')
const supabaseRoutes = require('./auth/supabase')
const walloraWallpapers = require('./wallora/wallpapers')
const lumaStore = require('./lumastore/store')
const blogRoutes = require('./blog')

// Vercel (Rolldown) liefert gebündelte Module in wechselnden Formen.
type RouterModule =
    express.Router | { default?: RouterModule } | (() => RouterModule)
const asRouter = (module: RouterModule): express.Router | null => {
    let value: unknown = module
    for (let depth = 0; depth < 5 && value != null; depth++) {
        if (typeof value === 'function') {
            const candidate = value as express.Router
            if (
                typeof candidate.use === 'function' &&
                typeof candidate.get === 'function'
            )
                return candidate
            value = (value as () => unknown)()
            continue
        }
        const wrapped = value as { default?: unknown }
        if (typeof wrapped.default === 'function') {
            const candidate = wrapped.default as express.Router
            if (
                typeof candidate.use === 'function' &&
                typeof candidate.get === 'function'
            )
                return candidate
            value = (wrapped.default as () => unknown)()
            continue
        }
        if (wrapped.default && typeof wrapped.default === 'object') {
            value = wrapped.default
            continue
        }
        return null
    }
    return null
}

router.use('/health', asRouter(health))
router.use('/auth', asRouter(supabaseRoutes))
router.use('/wallora/wallpapers', asRouter(walloraWallpapers))
router.use('/lumastore', asRouter(lumaStore))
router.use('/blog', asRouter(blogRoutes))

router.get('/', (req: Request, res: Response) => {
    res.json({
        message: 'Welcome to the All API v2!',
        version: require('../../package.json').version,
        endpoints: {
            'cross endpoints': {
                health: '/health',
                login: '/auth/login',
                logout: '/auth/logout',
            },
            'Wallora endpoints': {
                wallpapers: '/wallora/wallpapers',
            },
            'Luma Store endpoints': {
                apps: '/lumastore/apps',
                games: '/lumastore/games',
                metadataWebhook: '/lumastore/metadata/webhook',
                appDetails: '/lumastore/apps/:id',
                ratings: '/lumastore/apps/:id/ratings',
                myRating: '/lumastore/apps/:id/rating/me',
                setMyRating: 'PUT /lumastore/apps/:id/rating/me',
                deleteMyRating: 'DELETE /lumastore/apps/:id/rating/me',
                resolveSource:
                    '/lumastore/sources/resolve?url=<repository-or-direct-url>&platform=Android',
            },
            'MD-Blog endpoints': {
                posts: '/blog/posts',
                postDetails: '/blog/posts/:slug',
                categories: '/blog/categories',
            },
        },
    })
})

export = router
