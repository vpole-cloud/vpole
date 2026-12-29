// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Locator, Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectTextInsideViewport,
  mobile,
  useTheme,
} from './support/layout'
import { ada, alpha, emptyOverview, memberOf } from './support/world'

test.beforeEach(async ({ signIn, api }) => {
  await signIn(ada)
  emptyOverview(api)
})

/**
 * What each step points at, found as a person finds it and not by its identifier. So a removed or
 * renamed element fails here, although the console would only leave its step out.
 */
const steps = [
  ['Tenant', (page: Page) => page.getByRole('button', { name: /^Tenant: /, includeHidden: true })],
  ['Menu', (page: Page) => page.getByRole('navigation', { name: 'Primary', includeHidden: true })],
  [
    'Resource groups',
    (page: Page) =>
      page
        .getByRole('navigation', { name: 'Primary', includeHidden: true })
        .getByRole('link', { name: 'Resource groups', includeHidden: true }),
  ],
  [
    'Search',
    (page: Page) => page.getByRole('button', { name: 'Search and commands', includeHidden: true }),
  ],
  [
    'Guide',
    (page: Page) =>
      page
        .getByRole('banner', { includeHidden: true })
        .getByRole('link', { name: 'Guide', includeHidden: true }),
  ],
] as const

const introduction = (page: Page) => page.getByRole('dialog', { name: 'How the console works' })
const offer = (page: Page) => page.getByRole('region', { name: 'Introduction' })
const next = (page: Page) => introduction(page).getByRole('button', { name: 'Next' })

/** The frame is around the element, or around its part above the card, and the card covers neither. */
async function expectFramed(page: Page, element: Locator) {
  await expect
    .poll(async () => {
      const frame = await page.locator('.introduction__frame').boundingBox()
      const card = await page.locator('.introduction__card').boundingBox()
      const box = await element.boundingBox()
      const { width, height } = page.viewportSize()!
      if (!frame || !card || !box) return 'something is not shown'
      if (Math.abs(frame.x - box.x) > 5 || Math.abs(frame.y - box.y) > 5) return 'another place'
      if (Math.abs(frame.width - box.width) > 9) return 'another width'
      // The whole menu can be higher than the space for it.
      const cut = box.height > height / 2
      if (cut ? frame.height < 40 : Math.abs(frame.height - box.height) > 9) return 'another height'
      if (
        frame.x < card.x + card.width &&
        card.x < frame.x + frame.width &&
        frame.y < card.y + card.height &&
        card.y < frame.y + frame.height
      )
        return 'under the card'
      return [frame, card].every(
        (item) =>
          item.x >= 0 &&
          item.y >= 0 &&
          item.x + item.width <= width &&
          item.y + item.height <= height,
      )
        ? 'framed'
        : 'outside the window'
    })
    .toBe('framed')
}

test('a Viewer completes it by keyboard, and it sends no request', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  await page.goto('/')
  const start = offer(page).getByRole('button', { name: 'Start' })
  await expect(start).toBeVisible()
  await expect(introduction(page)).toHaveCount(0)
  await page.waitForLoadState('networkidle')
  const requests = api.requests.length
  await start.press('Enter')
  for (const [index, [title, element]] of steps.entries()) {
    await expect(introduction(page).locator('[aria-live=polite]')).toContainText(
      `${index + 1} of ${steps.length}${title}`,
    )
    await expectFramed(page, element(page))
    // Nothing moves by itself, so there is nothing to reduce for a reader who wants less motion.
    expect(await page.evaluate(() => document.getAnimations().length)).toBe(0)
    const button = introduction(page).getByRole('button', {
      name: index < steps.length - 1 ? 'Next' : 'Done',
    })
    await expect(button).toBeFocused()
    await page.keyboard.press('Enter')
  }
  await expect(introduction(page)).toHaveCount(0)
  await expect(offer(page)).toHaveCount(0)
  await expect(page.getByRole('main')).toBeFocused()
  expect(api.requests.length).toBe(requests)

  await page.reload()
  await expect(page.getByRole('heading', { name: 'Welcome to Alpha' })).toBeVisible()
  await expect(offer(page)).toHaveCount(0)
})

test('Skip and Escape return to the offer, and Not now hides it for this user', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  await page.goto('/')
  const start = offer(page).getByRole('button', { name: 'Start' })
  await start.click()
  await next(page).click()
  await page.keyboard.press('Escape')
  await expect(introduction(page)).toHaveCount(0)
  await expect(start).toBeFocused()
  await start.click()
  await introduction(page).getByRole('button', { name: 'Skip' }).click()
  await expect(start).toBeFocused()

  await offer(page).getByRole('button', { name: 'Not now' }).click()
  await expect(offer(page)).toHaveCount(0)
  await expect(page.getByRole('main')).toBeFocused()
  await page.reload()
  await expect(page.getByRole('heading', { name: 'Welcome to Alpha' })).toBeVisible()
  await expect(offer(page)).toHaveCount(0)

  // The Guide starts it again and gets the focus back.
  await page.getByRole('banner').getByRole('link', { name: 'Guide' }).click()
  const card = page.getByRole('button', { name: /See how the console works/ })
  await card.press('Enter')
  await expectFramed(page, steps[0][1](page))
  await page.keyboard.press('Escape')
  await expect(card).toBeFocused()
})

test('another user of the browser gets the offer', async ({ page, api, signIn }) => {
  memberOf(api, alpha)
  await page.goto('/')
  await offer(page).getByRole('button', { name: 'Not now' }).click()
  await signIn({ subject: 'user-grace', username: 'grace' })
  await page.goto('/')
  await expect(offer(page)).toBeVisible()
})

test('the focus stays in the introduction', async ({ page, api }) => {
  memberOf(api, alpha)
  await page.goto('/')
  await offer(page).getByRole('button', { name: 'Start' }).click()
  await next(page).click()
  await introduction(page).getByRole('button', { name: 'Back' }).press('Enter')
  // Back is gone on the first step.
  await expect(next(page)).toBeFocused()
  for (let press = 0; press < 6; press++) {
    await page.keyboard.press('Tab')
    expect(
      await page.evaluate(
        () =>
          document.activeElement === document.body ||
          Boolean(document.activeElement?.closest('dialog.introduction')),
      ),
    ).toBe(true)
  }
  await page.keyboard.press('Control+k')
  await expect(page.getByRole('combobox')).toHaveCount(0)
})

test('the frame follows its element when the window changes during a step', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  await page.setViewportSize(desktop)
  await page.goto('/')
  await offer(page).getByRole('button', { name: 'Start' }).click()
  await next(page).click()
  await next(page).click()
  const [, groups] = steps[2]
  await expectFramed(page, groups(page))
  for (const size of [mobile, { width: 800, height: 600 }, { width: 1200, height: 300 }, desktop]) {
    await page.setViewportSize(size)
    await expectFramed(page, groups(page))
    await expect(next(page)).toBeFocused()
  }
  // A font that loads late or a longer name moves the menu.
  await page.evaluate(() => {
    document.querySelector<HTMLElement>('.side-nav__brand')!.style.height = '90px'
  })
  await expectFramed(page, groups(page))
  await introduction(page).getByRole('button', { name: 'Skip' }).click()
  await page.setViewportSize(mobile)
  await expect(page.getByRole('navigation', { name: 'Primary' })).toBeHidden()
})

test('the menu returns to its place', async ({ page, api }) => {
  memberOf(api, alpha)
  await page.setViewportSize({ width: 1200, height: 400 })
  await page.goto('/')
  const menu = page.locator('.app-shell__side-nav .side-nav')
  const position = () => menu.evaluate((element) => Math.round(element.scrollTop))
  await expect(page.getByRole('link', { name: 'Members' })).toBeAttached()
  await menu.evaluate((element) => element.scrollTo(0, 300))
  expect(await position()).toBe(300)
  await offer(page).getByRole('button', { name: 'Start' }).click()
  await expectFramed(page, steps[0][1](page))
  expect(await position()).toBeLessThan(100)
  await page.keyboard.press('Escape')
  await expect.poll(position).toBe(300)
})

for (const theme of ['light', 'dark'] as const)
  for (const size of [
    desktop,
    // Room for all entries of the menu.
    { width: 1440, height: 1100 },
    mobile,
    { width: 320, height: 568 },
    // A phone on its side, and a window at 400 percent.
    { width: 844, height: 390 },
    { width: 320, height: 256 },
  ])
    test(`every step is readable at ${size.width} by ${size.height} in the ${theme} theme`, async ({
      page,
      api,
    }) => {
      memberOf(api, { ...alpha, name: 'A tenant with quite a long name that needs a lot of room' })
      await useTheme(page, theme)
      await page.setViewportSize(size)
      await page.goto('/')
      await expect(offer(page)).toBeVisible()
      await expectReadableText(offer(page))
      await expectFitsViewport(page)
      await offer(page).getByRole('button', { name: 'Start' }).click()
      for (const [index, [title, element]] of steps.entries()) {
        await expect(introduction(page).getByRole('heading', { name: title })).toBeVisible()
        await expectFramed(page, element(page))
        // Here the entries do not all fit at first, but the menu can show the last one.
        if (title === 'Menu' && size === desktop)
          await expect(
            element(page).getByRole('link', { includeHidden: true }).last(),
          ).toBeInViewport({ ratio: 1 })
        // The menu stays in its place while its entries fit. Otherwise it scrolls only until the last one is in sight.
        if (size.height > 500) {
          const scrolled = await page
            .locator('.app-shell__side-nav .side-nav')
            .evaluate((menu) => menu.scrollTop)
          if (size.height > 1000) expect(scrolled).toBe(0)
          if (scrolled) {
            const entries = await steps[1][1](page).boundingBox()
            expect(Math.abs(entries!.y + entries!.height - (size.height - 8))).toBeLessThanOrEqual(
              1,
            )
          }
        }
        await expectReadableText(introduction(page).locator('.introduction__card'))
        await expectTextInsideViewport(introduction(page).locator('h2, p, button'))
        await expectFitsViewport(page)
        await introduction(page)
          .getByRole('button', { name: index < steps.length - 1 ? 'Next' : 'Done' })
          .click()
      }
      await expect(offer(page)).toHaveCount(0)
      if (size.width < 1000)
        await expect(page.getByRole('navigation', { name: 'Primary' })).toBeHidden()
    })
