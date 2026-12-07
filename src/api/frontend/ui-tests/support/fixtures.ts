// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { test as base, type Page } from '@playwright/test'
import type { UiTestIdentity, UiTestState } from '../../src/test/uiTestKeycloak'
import { FakePoleApi } from './fakePoleApi'
import { OpenApiContract } from './openApiContract'
import { browserEndpointVariable, consoleUrlVariable } from './globalSetup'

const required = (name: string) => {
  const value = process.env[name]
  if (!value) throw new Error(`${name} is not set; run UI tests through playwright.config.ts.`)
  return value
}

export const test = base.extend<
  { api: FakePoleApi; signIn: (identity: UiTestIdentity) => Promise<void> },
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
    await api.attach(page)
    await use(api)
    api.verify()
  },
  signIn: async ({ page }, use) => {
    await use(async (identity) => {
      await page.addInitScript(
        (state: UiTestState) => {
          window.__POLE_UI_TEST__ = state
        },
        { identity },
      )
    })
  },
})

export { expect } from '@playwright/test'

/** The calls the console made to its identity provider, such as `login` and `logout`. */
export const authCalls = (page: Page) =>
  page.evaluate(() => window.__POLE_UI_TEST__?.authCalls ?? [])
