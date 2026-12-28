// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { expectTenant, selectTenant } from './support/shell'
import { ada, alpha, beta, emptyOverview, memberOf, page as pageOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('an address with a section opens there, also after a reload', async ({ page, api }) => {
  memberOf(api, alpha)
  emptyOverview(api)
  const limits = page.getByRole('heading', { name: 'Limits' })
  // The article arrives long after the address and the page around it.
  let downloads = 0
  await page.route(/resource-groups-[^/]*\.js$/, async (route) => {
    downloads++
    await new Promise((resolve) => setTimeout(resolve, 600))
    await route.continue()
  })
  await page.setViewportSize({ width: 1440, height: 500 })
  await page.goto('/guide/resource-groups#limits')
  await expect(limits).toBeFocused()
  await expect(limits).toBeInViewport()
  await page.reload()
  await expect(limits).toBeFocused()
  await expect(limits).toBeInViewport()
  expect(downloads).toBeGreaterThan(0)
  // Below the top band, not behind it.
  const band = (await page.getByRole('banner').boundingBox())!
  expect((await limits.boundingBox())!.y).toBeGreaterThanOrEqual(band.y + band.height)
})

test('an article stays open when the reader selects another tenant', async ({ page, api }) => {
  memberOf(api, alpha, beta)
  emptyOverview(api)
  await page.goto('/guide/resource-groups')
  await expectTenant(page, alpha.id)
  await selectTenant(page, beta.id)
  await expectTenant(page, beta.id)
  await expect(page).toHaveURL('/guide/resource-groups')
  await expect(page.getByRole('heading', { name: 'Resource groups', level: 1 })).toBeVisible()
})

test('Back returns to the place that was left', async ({ page, api }) => {
  memberOf(api, alpha)
  emptyOverview(api)
  await page.setViewportSize({ width: 1440, height: 400 })
  await page.goto('/guide/resource-groups')
  const position = () => page.evaluate(() => Math.round(window.scrollY))
  await expect(page.getByRole('heading', { name: 'Limits' })).toBeAttached()

  await page.evaluate(() => window.scrollTo(0, 150))
  await page.getByRole('complementary').getByRole('link', { name: 'Limits' }).click()
  await expect(page).toHaveURL('/guide/resource-groups#limits')
  await expect(page.getByRole('heading', { name: 'Limits' })).toBeFocused()
  expect(await position()).toBeGreaterThan(300)
  await page.goBack()
  await expect.poll(position).toBe(150)

  await page.evaluate(() => window.scrollTo(0, 250))
  await page.getByRole('banner').getByRole('link', { name: 'Guide' }).click()
  await expect(page.getByRole('heading', { name: 'Guide', level: 1 })).toBeVisible()
  await expect.poll(position).toBe(0)
  await page.goBack()
  await expect(page.getByRole('heading', { name: 'Limits' })).toBeAttached()
  await expect.poll(position).toBe(250)

  // The same from an address that names a section.
  await page.getByRole('complementary').getByRole('link', { name: 'Limits' }).click()
  await expect(page).toHaveURL('/guide/resource-groups#limits')
  await page.evaluate(() => window.scrollTo(0, 100))
  await page.getByRole('banner').getByRole('link', { name: 'Guide' }).click()
  await expect(page.getByRole('heading', { name: 'Guide', level: 1 })).toBeVisible()
  await page.goBack()
  await expect(page.getByRole('heading', { name: 'Limits' })).toBeAttached()
  await expect.poll(position).toBe(100)

  // Forward, then the article again: a new visit starts at the top.
  await page.goForward()
  await page.getByRole('main').getByRole('link', { name: 'Resource groups' }).click()
  await expect(page.getByRole('heading', { name: 'Limits' })).toBeAttached()
  await expect.poll(position).toBe(0)
})

test('the empty list of groups leads to the article, and the article to the list', async ({
  page,
  api,
}) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  emptyOverview(api)
  await page.goto('/resource-groups')
  await page.getByRole('link', { name: 'How resource groups work' }).click()
  await expect(page).toHaveURL('/guide/resource-groups')
  const article = page.getByRole('main')
  await expect(article.getByRole('heading', { name: 'Resource groups', level: 1 })).toBeVisible()
  await article.getByRole('link', { name: 'Open Resource groups' }).click()
  await expect(page).toHaveURL('/resource-groups')
})

test('an article leads to a section of another one', async ({ page, api }) => {
  memberOf(api, alpha)
  emptyOverview(api)
  await page.goto('/guide/resource-groups')
  await page.getByRole('main').getByRole('link', { name: 'role', exact: true }).click()
  await expect(page).toHaveURL('/guide/organization#roles')
  await expect(page.getByRole('heading', { name: 'Roles' })).toBeFocused()
})

test('search finds an article by a word that its title does not have', async ({ page, api }) => {
  memberOf(api, alpha)
  emptyOverview(api)
  api.on('GET', '/api/v1/search', (request) => ({ body: pageOf(request) }))
  await page.goto('/guide')
  // The shortcut works once the tenant is known.
  await expect(page.getByRole('banner').getByRole('button', { name: /Search/ })).toBeEnabled()
  await page.keyboard.press('Control+k')
  await page.getByRole('combobox').fill('namespace')
  await expect(page.getByRole('option')).toHaveText(['Resource groupsArticle'])
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL('/guide/resource-groups')
})

test('a person without a tenant reads the Guide by keyboard', async ({ page, api }) => {
  memberOf(api)
  await page.goto('/')
  await page.getByRole('link', { name: 'Read how vPole works' }).press('Enter')
  await expect(page).toHaveURL('/guide')
  await expect(page.getByRole('navigation', { name: 'Primary' })).toHaveCount(0)
  await expect(page.getByText('Ask an owner of a tenant to invite you.')).toBeVisible()
  // The introduction explains the menu of a tenant.
  await expect(page.getByRole('button', { name: /See how the console works/ })).toHaveCount(0)
  await page.getByRole('main').getByRole('link', { name: 'Resource groups' }).press('Enter')
  await expect(page).toHaveURL('/guide/resource-groups')
  await expect(page.getByText('Join a tenant to open Resource groups.')).toBeVisible()
  await expect(page.getByRole('link', { name: 'Open Resource groups' })).toHaveCount(0)
  await page.reload()
  await page.getByRole('link', { name: 'Limits' }).press('Enter')
  await expect(page.getByRole('heading', { name: 'Limits' })).toBeFocused()
  await page.getByRole('banner').getByRole('link', { name: 'vPole' }).press('Enter')
  await expect(page.getByRole('heading', { name: 'You have no tenant yet' })).toBeVisible()
})

for (const theme of ['light', 'dark'] as const)
  for (const width of [mobile.width, 320])
    test(`the Guide fits a screen of ${width} pixels in the ${theme} theme`, async ({
      page,
      api,
    }) => {
      memberOf(api, { ...alpha, name: 'A tenant with quite a long name' })
      emptyOverview(api)
      await useTheme(page, theme)
      await page.setViewportSize({ width, height: mobile.height })
      await page.goto('/guide')
      const guide = page.getByRole('banner').getByRole('link', { name: 'Guide' })
      await expect(guide).toHaveAttribute('aria-current', 'page')
      await expectFitsViewport(page)
      await expectReadableText(page.locator('.app-shell'))
      await page.getByRole('main').getByRole('link', { name: 'Resource groups' }).click()
      await expect(page.getByRole('link', { name: 'Open Resource groups' })).toBeVisible()
      await expect(page.getByRole('navigation', { name: 'On this page' })).toBeHidden()
      await expectFitsViewport(page)
      await expectReadableText(page.locator('.app-shell'))
      // An article with a table.
      await page.goto('/guide/organization')
      await expect(page.getByRole('table')).toBeVisible()
      await expectFitsViewport(page)
      await expectReadableText(page.locator('.app-shell'))
    })
