// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fileURLToPath } from 'node:url'
import react from '@vitejs/plugin-react'
import type { Plugin } from 'vite'
import { configDefaults, defineConfig } from 'vitest/config'

const keycloakModule = fileURLToPath(new URL('./src/auth/keycloak.ts', import.meta.url))
const uiTestKeycloakModule = fileURLToPath(new URL('./src/test/uiTestKeycloak.ts', import.meta.url))

/** The ui-test build signs in through a fake identity instead of Keycloak; no other mode sees it. */
const uiTestAuth = (): Plugin => ({
  name: 'pole-ui-test-auth',
  enforce: 'pre',
  async resolveId(source, importer, options) {
    const resolved = await this.resolve(source, importer, { ...options, skipSelf: true })
    return resolved?.id === keycloakModule ? uiTestKeycloakModule : null
  },
})

// https://vite.dev/config/
export default defineConfig(({ mode }) => ({
  plugins: [react(), ...(mode === 'ui-test' ? [uiTestAuth()] : [])],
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
