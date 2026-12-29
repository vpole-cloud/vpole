// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fileURLToPath } from 'node:url'
import react from '@vitejs/plugin-react'
import type { Plugin } from 'vite'
import { configDefaults, defineConfig } from 'vitest/config'
import { articles } from './scripts/articles.ts'
import { sandbox } from './sandbox/vitePlugin.ts'
import { rejectTestModules } from './scripts/assertProductionBundle.mjs'

const source = (path: string) => fileURLToPath(new URL(path, import.meta.url))
const uiTestRealtime = source('./src/test/uiTestRealtime.ts')
/** Modules the ui-test build replaces; no other mode sees the replacements. */
const uiTestModules = new Map([
  // Signs in through a fake identity instead of Keycloak.
  [source('./src/auth/keycloak.ts'), source('./src/test/uiTestKeycloak.ts')],
  // A realtime hub each test may enable and drive.
  [source('./src/realtime/connection.ts'), uiTestRealtime],
  [source('./src/realtime/enabled.ts'), uiTestRealtime],
])

/** The sandbox also signs in through a fake identity and leaves realtime off. */
const sandboxModules = new Map([
  ...uiTestModules,
  [source('./src/auth/keycloak.ts'), source('./sandbox/keycloak.ts')],
])

const replaceModules = (modules: ReadonlyMap<string, string>): Plugin => ({
  name: 'pole-replace-modules',
  enforce: 'pre',
  async resolveId(source, importer, options) {
    const resolved = await this.resolve(source, importer, { ...options, skipSelf: true })
    return (resolved && modules.get(resolved.id)) ?? null
  },
})

const modePlugins = (mode: string, command: 'build' | 'serve') => {
  if (mode === 'ui-test') return [replaceModules(uiTestModules)]
  if (mode !== 'sandbox') return [rejectTestModules(import.meta.dirname)]
  if (command === 'build')
    throw new Error('The sandbox only runs in the dev server: npm run dev:sandbox')
  return [replaceModules(sandboxModules), sandbox()]
}

// https://vite.dev/config/
export default defineConfig(({ mode, command }) => ({
  plugins: [react(), articles(), ...modePlugins(mode, command)],
  test: {
    setupFiles: ['./src/test/setup.ts'],
    // The afterEach of the setup file must run before the one of the test file. This also means that
    // several afterEach hooks at one level run in the order they are written, not in reverse.
    sequence: { hooks: 'list' },
    // Playwright owns ui-tests; see playwright.config.ts.
    exclude: [...configDefaults.exclude, 'ui-tests/**'],
    coverage: {
      provider: 'v8',
      include: ['src/**/*.{ts,tsx}'],
      exclude: ['src/**/*.test.{ts,tsx}', 'src/**/*.d.ts'],
      reporter: ['text-summary', 'html', 'cobertura', 'json-summary'],
    },
  },
}))
