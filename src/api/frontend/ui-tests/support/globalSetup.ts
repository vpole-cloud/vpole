// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fileURLToPath } from 'node:url'
import { createServer, preview } from 'vite'
import { startBrowserContainer } from './browserContainer'

export const consoleUrlVariable = 'POLE_UI_CONSOLE_URL'
export const sandboxUrlVariable = 'POLE_UI_SANDBOX_URL'
export const browserEndpointVariable = 'POLE_UI_BROWSER_WS'

/**
 * Serves the ui-test build and the sandbox, and starts the browser container, once per run. Workers
 * inherit the addresses through the environment.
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
  // Its own cache, so a sandbox that a developer runs meanwhile is not disturbed.
  const sandbox = await createServer({
    root,
    mode: 'sandbox',
    logLevel: 'error',
    cacheDir: 'node_modules/.vite-ui-test-sandbox',
    server: { host: '127.0.0.1', port: 4400, strictPort: false },
  })
  const stop = async () => {
    await Promise.all([server.close(), sandbox.close()])
  }
  let browser
  try {
    await sandbox.listen()
    browser = await startBrowserContainer()
  } catch (error) {
    await stop()
    throw error
  }
  process.env[consoleUrlVariable] = consoleUrl
  process.env[sandboxUrlVariable] = sandbox.resolvedUrls!.local[0]
  process.env[browserEndpointVariable] = browser.wsEndpoint
  return async () => {
    await browser.stop()
    await stop()
  }
}
