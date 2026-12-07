import type { Request, Response, NextFunction } from 'express'

const publicRoute =
    /^\/v2\/(?:lumastore\/(?:games(?:\/[^/]+)?|apps(?:\/[^/]+(?:\/(?:ratings|reviews))?)?|developers\/[^/]+)|blog\/(?:posts(?:\/[^/]+)?|categories))\/?$/i

export function publicCache(req: Request, res: Response, next: NextFunction) {
    // These routes return the same public data regardless of cookies or session.
    if (req.method !== 'GET' || !publicRoute.test(req.path)) return next()

    const send = res.send
    res.send = function (this: Response, body?: unknown) {
        const control = this.get('Cache-Control') || ''
        const cacheable =
            !req.get('authorization') &&
            this.statusCode === 200 &&
            typeof body === 'string' &&
            /^application\/json\b/i.test(this.get('Content-Type') || '') &&
            !this.get('Set-Cookie') &&
            !/\b(?:private|no-store|no-cache)\b/i.test(control)

        if (cacheable) {
            this.set('Cache-Control', 'public, max-age=15')
            this.set('Vercel-CDN-Cache-Control', 'public, s-maxage=60')
        } else {
            this.set('Cache-Control', 'no-store')
            this.set('Vercel-CDN-Cache-Control', 'no-store')
        }
        return send.call(this, body)
    }
    next()
}
