// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only
// @vitest-environment node

import { readdirSync } from 'node:fs'
import { join } from 'node:path'
import { build } from 'vite'
import { expect, test } from 'vitest'
import { articles } from '../scripts/articles'
import { rejectTestModules } from '../scripts/assertProductionBundle.mjs'

const root = join(import.meta.dirname, '..')

/** Builds a production bundle whose only own module is `code`. */
const bundle = (code: string) =>
  build({
    root,
    configFile: false,
    envFile: false,
    logLevel: 'silent',
    plugins: [
      articles(),
      rejectTestModules(root),
      {
        name: 'entry',
        resolveId: (id) => (id === 'entry' ? join(root, 'src/entry.ts') : null),
        load: (id) => (id === join(root, 'src/entry.ts') ? code : null),
      },
    ],
    build: { write: false, rollupOptions: { input: 'entry' } },
  })

const modules = readdirSync(import.meta.dirname).filter((name) => !name.includes('.test.'))

test.each(modules)('a production build rejects sandbox/%s', async (name) => {
  await expect(bundle(`import '../sandbox/${name}'`)).rejects.toThrow(`/sandbox/${name}`)
})

test.each(['../sandbox/reads', '../ui-tests/support/world', './test/uiTestKeycloak'])(
  'a production build rejects a dynamic import of %s',
  async (path) => {
    await expect(bundle(`void import('${path}')`)).rejects.toThrow(
      'imports test or sandbox modules',
    )
  },
)

test('a production build accepts the modules of the console', async () => {
  await expect(bundle(`import './api/transport'`)).resolves.toBeDefined()
})
