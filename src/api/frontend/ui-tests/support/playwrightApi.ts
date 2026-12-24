// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { BrowserContext, Page } from '@playwright/test'
import { recordRequest, type FakePoleApi } from './fakePoleApi'

/** Answers every API request of a page, or of all pages in a context, from `api`. */
export const attachFakeApi = (target: Page | BrowserContext, api: FakePoleApi) =>
  target.route(
    (url) => url.pathname.startsWith('/api/'),
    async (route) => {
      const request = route.request()
      await route.fulfill(
        await api.answer(
          recordRequest(
            request.method(),
            new URL(request.url()),
            await request.allHeaders(),
            request.postData(),
          ),
        ),
      )
    },
  )
