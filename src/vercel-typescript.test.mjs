import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { test } from 'node:test'

const require = createRequire(import.meta.url)
const root = fileURLToPath(new URL('../', import.meta.url))

test('Vercel-style external TypeScript config resolves project Node types', async () => {
    const temporary = await mkdtemp(join(tmpdir(), 'vercel-typescript-test-'))
    try {
        const config = join(temporary, 'tsconfig.json')
        await writeFile(
            config,
            JSON.stringify({
                extends: join(root, 'tsconfig.json'),
                compilerOptions: {
                    rootDir: root,
                    outDir: join(temporary, 'output'),
                    sourceMap: true,
                    inlineSources: true,
                    noEmit: false,
                    noCheck: false,
                    incremental: false,
                    composite: false,
                    rewriteRelativeImportExtensions: true,
                },
                files: [join(root, 'src/index.ts')],
                include: [],
                exclude: [],
            })
        )
        const packagePath = require.resolve('typescript/package.json')
        const compilerPackage = JSON.parse(await readFile(packagePath, 'utf8'))
        const compiler = resolve(dirname(packagePath), compilerPackage.bin.tsc)
        const result = spawnSync(
            process.execPath,
            [compiler, '--project', config],
            {
                cwd: root,
                encoding: 'utf8',
                timeout: 30000,
            }
        )
        assert.ifError(result.error)
        assert.equal(result.status, 0, `${result.stdout}\n${result.stderr}`)
    } finally {
        await rm(temporary, { recursive: true, force: true })
    }
})
