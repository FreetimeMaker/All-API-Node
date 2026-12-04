const router = require('express').Router()

router.get('/', (req, res) => {
    const result = {
        status: 'ok',
        service: 'All API',
        version: '1.5.0',
        timestamp: new Date().toISOString(),
        checks: {},
    }

    res.status(200).json(result)
})

module.exports = router
