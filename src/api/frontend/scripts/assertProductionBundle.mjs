// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Fails the production build when it contains the ui-test sign-in or realtime hub, which only
// `--mode ui-test` and the sandbox may use, or any part of the sandbox.
import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

export const uiTestAuthMarker = 'pole-ui-test-auth'
/** Strings only the sandbox contains: its state, its panel and its resources. */
export const sandboxMarkers = ['pole-sandbox', 'sandbox-panel', 'svc-checkout']
/** Strings only the ui-test replacement modules and the sandbox contain. */
export const uiTestMarkers = [uiTestAuthMarker, '__POLE_UI_TEST_REALTIME__', ...sandboxMarkers]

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
        console.error(
            `The production bundle contains ui-test or sandbox modules: ${leaking.join(', ')}`,
        )
        process.exit(1)
    }
}
