// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { recordRequest, type FakePoleApi } from './fakePoleApi'

/** Answers every API request of `page` from `api`. */
export const attachFakeApi = (page: Page, api: FakePoleApi) =>
  page.route(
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
