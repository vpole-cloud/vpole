// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fileURLToPath } from 'node:url'
import { preview } from 'vite'
import { startBrowserContainer } from './browserContainer'

export const consoleUrlVariable = 'POLE_UI_CONSOLE_URL'
export const browserEndpointVariable = 'POLE_UI_BROWSER_WS'

/**
 * Serves the ui-test build and starts the browser container once per run. Workers inherit both
 * addresses through the environment.
 */
export default async function globalSetup() {
  const root = fileURLToPath(new URL('../..', import.meta.url))
  const server = await preview({
    root,
    mode: 'ui-test',
    logLevel: 'warn',
    build: { outDir: 'dist-ui-test' },
    preview: { host: '127.0.0.1', port: 4300, strictPort: false },
  })
  const consoleUrl = server.resolvedUrls?.local[0]
  if (!consoleUrl) {
    await server.close()
    throw new Error('The ui-test preview server did not report its address.')
  }
  let browser
  try {
    browser = await startBrowserContainer()
  } catch (error) {
    await server.close()
    throw error
  }
  process.env[consoleUrlVariable] = consoleUrl
  process.env[browserEndpointVariable] = browser.wsEndpoint
  return async () => {
    await browser.stop()
    await server.close()
  }
}
