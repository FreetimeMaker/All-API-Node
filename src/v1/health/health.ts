import express = require('express')
import type { Request, Response } from 'express'
const router = express.Router()

router.get('/', (req: Request, res: Response) => {
    const result = {
        status: 'ok',
        service: 'All API',
        version: '1.5.0',
        timestamp: new Date().toISOString(),
        checks: {},
    }

    res.status(200).json(result)
})

export = router
