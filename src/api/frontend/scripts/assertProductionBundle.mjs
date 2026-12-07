// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Fails the production build when it contains the ui-test sign-in, which only `--mode ui-test` may use.
import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

export const uiTestAuthMarker = 'pole-ui-test-auth'

if (process.argv[1] === fileURLToPath(import.meta.url)) {
    const directory = process.argv[2] ?? 'dist'
    const files = readdirSync(directory, { recursive: true, encoding: 'utf8' }).filter((file) =>
        /\.(js|html)$/.test(file),
    )
    if (files.length === 0) throw new Error(`No built files found in ${directory}.`)
    const leaking = files.filter((file) =>
        readFileSync(join(directory, file), 'utf8').includes(uiTestAuthMarker),
    )
    if (leaking.length) {
        console.error(`The production bundle contains the ui-test sign-in: ${leaking.join(', ')}`)
        process.exit(1)
    }
}
