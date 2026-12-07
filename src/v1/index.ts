import express = require('express')
import type { Request, Response, NextFunction } from 'express'
const router = express.Router()
const health = require('./health/health')
const supabaseRoutes = require('./auth/supabase')
const walloraWallpapers = require('./wallora/wallpapers')

// Vercel (Rolldown) liefert gebündelte Module in wechselnden Formen:
// { default: <router> }, { default: { default: <router> } }, Memo-Wrapper-
// Funktion oder direkt die Funktion. asRouter entpackt rekursiv bis zum echten
// express.Router (max. 5 Ebenen, um zyklische Strukturen auszuschließen).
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

router.get('/', (req: Request, res: Response) => {
    res.json({
        version: '1.5.0',
        message:
            'This API Version is deprecated please visit /v2 instead of /v1.',
        endpoints: {
            'cross endpoints': {
                health: '/health',
                login: '/auth/login',
                logout: '/auth/logout',
            },
            'Wallora endpoints': {
                wallpapers: '/wallora/wallpapers',
            },
        },
    })
})

export = router
