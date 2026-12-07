import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { test } from 'node:test'
import { runInNewContext } from 'node:vm'

const source = readFileSync(new URL('./store.js', import.meta.url), 'utf8')
const context = {
    require: createRequire(import.meta.url),
    module: { exports: {} },
}
runInNewContext(
    `${source}\nmodule.exports = { normalizeApp, assetPlatform }`,
    context
)
const { normalizeApp, assetPlatform } = context.module.exports

test('MSIX and AppImage are not recognized as supported release formats', () => {
    for (const name of [
        'app.msix',
        'APP.MSIX',
        'app.AppImage',
        'app.appimage',
    ]) {
        assert.equal(assetPlatform(name), 'Other')
    }
})

for (const [platform, extensions] of [
    ['Windows', ['exe', 'msi']],
    ['Linux', ['rpm', 'deb']],
]) {
    for (const extension of extensions) {
        test(`${platform} ${extension} downloads are preserved and selectable`, () => {
            const desktop = {
                platform,
                download_url: `https://example.com/app.${extension}`,
                file_size_mb: 42,
            }
            const app = {
                platforms: [
                    desktop,
                    {
                        platform: 'Android',
                        download_url: 'https://example.com/app.apk',
                    },
                    { platform: 'iOS' },
                ],
            }
            const result = normalizeApp(app, platform.toLowerCase())
            assert.equal(result.platform, platform)
            assert.equal(result.download_url, desktop.download_url)
            assert.equal(result.file_size_mb, 42)
            assert.equal(result.platforms.length, 2)
            assert.equal(normalizeApp(app).platform, 'Android')
        })
    }
}

test('desktop-only apps use their available platform by default', () => {
    assert.equal(
        normalizeApp({ platforms: [{ platform: 'Linux' }] }).platform,
        'Linux'
    )
    assert.equal(normalizeApp({}).platform, null)
    assert.equal(
        normalizeApp({ platforms: [{ platform: 'Linux' }] }, 'windows')
            .download_url,
        null
    )
})
