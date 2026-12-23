// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { test as base, expect, type Page } from '@playwright/test'
import type { UiTestIdentity } from '../../src/test/uiTestKeycloak'
import type { RealtimeChange, RealtimeSubscription } from '../../src/realtime/types'
// Declares the window global through which tests drive the fake hub.
import type {} from '../../src/test/uiTestRealtime'
import { FakePoleApi } from './fakePoleApi'
import { attachFakeApi } from './playwrightApi'
import { OpenApiContract } from './openApiContract'
import { browserEndpointVariable, consoleUrlVariable } from './globalSetup'

const required = (name: string) => {
  const value = process.env[name]
  if (!value) throw new Error(`${name} is not set; run UI tests through playwright.config.ts.`)
  return value
}

/** The realtime hub as the server drives it; see `src/test/uiTestRealtime.ts`. */
export interface FakeRealtime {
  /** Connects the console to the fake hub when it next loads; realtime is off otherwise. */
  enable(): Promise<void>
  /** The subscriptions the console holds now. */
  subscriptions(): Promise<RealtimeSubscription[]>
  change(change: Omit<RealtimeChange, 'version'>): Promise<void>
  /** Drops and restores the connection, as a network interruption would. */
  reconnect(): Promise<void>
  revokeAccess(tenantId?: string): Promise<void>
}

// Init scripts merge into one state object, so signing in and enabling realtime compose in any order.
const mergeTestState = async (page: Page, state: object) => {
  await page.addInitScript((value) => {
    window.__POLE_UI_TEST__ = { ...window.__POLE_UI_TEST__, ...value }
  }, state)
}

export const test = base.extend<
  { api: FakePoleApi; signIn: (identity: UiTestIdentity) => Promise<void>; realtime: FakeRealtime },
  { contract: OpenApiContract }
>({
  // One parsed document and compiled schema cache per worker.
  contract: [
    async ({}, use) => {
      await use(new OpenApiContract())
    },
    { scope: 'worker' },
  ],
  // The browser runs in the pinned container that global setup started.
  browser: [
    async ({ playwright }, use) => {
      const browser = await playwright.chromium.connect(required(browserEndpointVariable))
      await use(browser)
      await browser.close()
    },
    { scope: 'worker' },
  ],
  baseURL: async ({}, use) => {
    await use(required(consoleUrlVariable))
  },
  api: async ({ page, contract }, use) => {
    const api = new FakePoleApi(contract)
    await attachFakeApi(page, api)
    await use(api)
    api.verify()
  },
  signIn: async ({ page }, use) => {
    await use((identity) => mergeTestState(page, { identity }))
  },
  realtime: async ({ page, api }, use) => {
    // Events reach the console only once it has connected.
    const connected = () =>
      expect
        .poll(() => page.evaluate(() => window.__POLE_UI_TEST_REALTIME__?.connected ?? false), {
          message: 'The console must connect to the realtime hub.',
        })
        .toBe(true)
    await use({
      enable: async () => {
        await mergeTestState(page, { realtime: true })
        // A realistic lifetime: the console schedules renewal shortly before expiry.
        api.on('POST', '/api/v1/realtime/session', () => ({
          body: { expiresAtUtc: new Date(Date.now() + 60 * 60 * 1000).toISOString() },
        }))
        api.on('DELETE', '/api/v1/realtime/session', () => ({ status: 204 }))
      },
      subscriptions: () =>
        page.evaluate(() => window.__POLE_UI_TEST_REALTIME__?.subscriptions ?? []),
      change: async (change) => {
        await connected()
        await page.evaluate((value) => window.__POLE_UI_TEST_REALTIME__!.change(value), change)
      },
      reconnect: async () => {
        await connected()
        await page.evaluate(() => {
          window.__POLE_UI_TEST_REALTIME__!.reconnecting()
          window.__POLE_UI_TEST_REALTIME__!.reconnected()
        })
      },
      revokeAccess: async (tenantId) => {
        await connected()
        await page.evaluate(
          (value) => window.__POLE_UI_TEST_REALTIME__!.revokeAccess(value),
          tenantId,
        )
      },
    })
  },
})

export { expect } from '@playwright/test'

/** The calls the console made to its identity provider, such as `login` and `logout`. */
export const authCalls = (page: Page) =>
  page.evaluate(() => window.__POLE_UI_TEST__?.authCalls ?? [])
