import { cp, mkdir } from 'node:fs/promises'

const source = new URL('../src/assets/', import.meta.url)
for (const directory of ['dist/assets/', 'public/assets/']) {
    const destination = new URL(`../${directory}`, import.meta.url)
    await mkdir(destination, { recursive: true })
    await cp(source, destination, { recursive: true })
}
