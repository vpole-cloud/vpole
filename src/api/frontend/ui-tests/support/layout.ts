// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, type Page } from '@playwright/test'

export const mobile = { width: 390, height: 844 }

/** The page must not scroll sideways; layout assertions that survive a redesign. */
export async function expectFitsViewport(page: Page) {
  await expect
    .poll(() => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), {
      message: 'The page must fit the viewport width.',
    })
    .toBe(true)
}
