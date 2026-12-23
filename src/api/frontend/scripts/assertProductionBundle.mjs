// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Keeps test code out of the production console, in two ways: the build fails when a module of the
// sandbox or the tests enters it, and the script fails when the built files contain the ui-test sign-in
// or realtime hub, which only `--mode ui-test` and the sandbox may use.
import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

export const uiTestAuthMarker = 'pole-ui-test-auth'
/** Strings only the ui-test replacement modules contain. */
export const uiTestMarkers = [uiTestAuthMarker, '__POLE_UI_TEST_REALTIME__']

const testFolders = ['sandbox', 'ui-tests', 'src/test']

/**
 * A Vite plugin that fails a build with any module from a test folder of `root`. It looks at where
 * modules come from, so it covers every file there, however the console imports it.
 */
export const rejectTestModules = (root) => ({
    name: 'pole-reject-test-modules',
    apply: 'build',
    buildEnd(error) {
        if (error) return
        const folders = testFolders.map((folder) => `${join(root, folder)}/`)
        const leaking = [...this.getModuleIds()].filter((id) =>
            folders.some((folder) => id.startsWith(folder)),
        )
        if (leaking.length)
            this.error(
                `The production console imports test or sandbox modules: ${leaking.join(', ')}`,
            )
    },
})

if (process.argv[1] === fileURLToPath(import.meta.url)) {
    const directory = process.argv[2] ?? 'dist'
    const files = readdirSync(directory, { recursive: true, encoding: 'utf8' }).filter((file) =>
        /\.(js|html)$/.test(file),
    )
    if (files.length === 0) throw new Error(`No built files found in ${directory}.`)
    const leaking = files.filter((file) => {
        const content = readFileSync(join(directory, file), 'utf8')
        return uiTestMarkers.some((marker) => content.includes(marker))
    })
    if (leaking.length) {
        console.error(`The production bundle contains ui-test modules: ${leaking.join(', ')}`)
        process.exit(1)
    }
}
