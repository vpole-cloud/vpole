// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fileURLToPath } from 'node:url'
import react from '@vitejs/plugin-react'
import type { Plugin } from 'vite'
import { configDefaults, defineConfig } from 'vitest/config'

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

const uiTestReplacements = (): Plugin => ({
  name: 'pole-ui-test-modules',
  enforce: 'pre',
  async resolveId(source, importer, options) {
    const resolved = await this.resolve(source, importer, { ...options, skipSelf: true })
    return (resolved && uiTestModules.get(resolved.id)) ?? null
  },
})

// https://vite.dev/config/
export default defineConfig(({ mode }) => ({
  plugins: [react(), ...(mode === 'ui-test' ? [uiTestReplacements()] : [])],
  test: {
    setupFiles: ['./src/test/setup.ts'],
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
