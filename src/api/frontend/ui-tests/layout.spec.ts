// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableComputeProfile,
  availableStorageProfile,
  availableDeploymentTarget,
  postgresCluster,
  redisService,
  resourceGroup,
  running,
  serviceWorkspace,
} from './support/resources'
import { expectTenant, openNavigation, openUserMenu, selectTenant } from './support/shell'
import { ada, alpha, beta, memberOf, page as pageOf } from './support/world'

const group = resourceGroup('group-data', { name: 'Customer data' })
const orders = postgresCluster('pg-orders', group, { name: 'orders' })
const billing = postgresCluster('pg-billing', group, { name: 'billing' })
const redis = redisService('rd-sessions', group, { name: 'sessions-cache' })
const postgresPath = (id: string) => `/api/v1/postgres/${id}`

/** Alpha has two databases and a Redis service. Beta has `inBeta` only. */
const world = (api: FakePoleApi, inBeta: (typeof orders)[] = []) => {
  memberOf(api, alpha, { ...beta, role: 'Owner', name: 'Beta '.repeat(12) + 'team' })
  serviceWorkspace(api, group, [])
  const databases = (tenantId?: string) => (tenantId === alpha.id ? [orders, billing] : inBeta)
  api.on('GET', '/api/v1/postgres', (request) => ({
    body: pageOf(request, databases(request.headers['x-pole-tenant-id'])),
  }))
  for (const database of [orders, billing]) {
    api.on('GET', postgresPath(database.id), (request) =>
      databases(request.headers['x-pole-tenant-id']).includes(database)
        ? { body: database }
        : { status: 404 },
    )
    running(api, 'pole/postgresql', database, group.id, [database.placement])
  }
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.on('GET', '/api/v1/redis-services', (request) => ({ body: pageOf(request, [redis]) }))
  api.json('GET', `/api/v1/redis-services/${redis.id}`, redis)
  running(api, 'pole/redis', redis, group.id, [redis.placement])
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
}
const main = (page: Page) => page.getByRole('main')
const title = (page: Page, name: string) => main(page).getByRole('heading', { level: 1, name })
const unsaved = (page: Page) => page.getByRole('dialog', { name: 'Discard unsaved changes?' })

/** The navigation scrolls and would cut off a menu that is wider, without the page overflowing. */
const expectTenantMenuInsideNavigation = async (page: Page) => {
  const outside = await page.getByRole('menu', { name: /^Tenant: / }).evaluate((menu) => {
    const bounds = menu.closest('.side-nav')!.getBoundingClientRect()
    return [menu, ...menu.querySelectorAll('*')]
      .filter((part) => {
        const box = part.getBoundingClientRect()
        return box.left < bounds.left || box.right > bounds.right
      })
      .map((part) => part.textContent)
  })
  expect(outside).toEqual([])
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

for (const theme of ['light', 'dark'] as const) {
  test(`the layout and its menus fit desktop and phone in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await useTheme(page, theme)
    world(api)
    await page.goto(`/postgres/${orders.id}`)
    await expect(title(page, 'orders')).toBeVisible()
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await openUserMenu(page)
      await expectReadableText(page.locator('body'))
      await expectFitsViewport(page)
      await page.keyboard.press('Escape')
      await openNavigation(page)
      await page
        .getByTestId('tenant-menu')
        .filter({ visible: true })
        .getByRole('button', { name: /^Tenant: / })
        .click()
      await expect(page.getByRole('menuitemradio', { name: /^Beta/ })).toBeVisible()
      await expectTenantMenuInsideNavigation(page)
      await expectReadableText(page.locator('body'))
      await expectFitsViewport(page)
      await page.keyboard.press('Escape')
      if (viewport === mobile) await page.keyboard.press('Escape')
    }
  })

  test(`a missing database and its choices fit desktop and phone in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await useTheme(page, theme)
    world(api)
    await page.goto('/postgres/pg-orders-of-nobody')
    api.problem('GET', postgresPath('pg-orders-of-nobody'), 404, { detail: 'Not found.' })
    await page.reload()
    await expect(title(page, 'This database was not found in')).toBeVisible()
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectReadableText(page.locator('body'))
      await expectFitsViewport(page)
    }
  })
}

test('the tenant and user menus work from the keyboard', async ({ page, api }) => {
  world(api)
  await page.goto('/postgres')
  await expect(title(page, 'PostgreSQL databases')).toBeVisible()
  const user = page.getByRole('button', { name: /^User menu: / })
  await user.focus()
  await page.keyboard.press('Enter')
  const checked = page.getByRole('menuitemradio', { checked: true })
  await expect(checked).toBeFocused()
  await page.keyboard.press('End')
  await expect(page.getByRole('menuitem', { name: 'Sign out' })).toBeFocused()
  await page.keyboard.press('ArrowDown')
  await expect(page.getByRole('menuitemradio', { name: 'Light' })).toBeFocused()
  await page.keyboard.press('ArrowDown')
  await page.keyboard.press('Enter')
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark')
  await expect(user).toBeFocused()
  await expect(page.getByRole('menu')).toHaveCount(0)

  const tenant = page.getByRole('button', { name: /^Tenant: / })
  await tenant.focus()
  await page.keyboard.press('Space')
  await page.keyboard.press('Escape')
  await expect(tenant).toBeFocused()
  await expect(tenant).toHaveAttribute('aria-expanded', 'false')
  await page.keyboard.press('Space')
  await page.keyboard.press('ArrowDown')
  await page.keyboard.press('Enter')
  await expectTenant(page, beta.id)
})

test('a phone opens the navigation in a drawer that a link closes', async ({ page, api }) => {
  world(api)
  await page.setViewportSize(mobile)
  await page.goto('/postgres')
  await expect(title(page, 'PostgreSQL databases')).toBeVisible()
  const menu = page.getByRole('button', { name: 'Menu', exact: true })
  await menu.click()
  const drawer = page.getByRole('dialog', { name: 'Navigation' })
  await expect(drawer).toBeVisible()
  await page.keyboard.press('Escape')
  await expect(drawer).toHaveCount(0)
  await expect(menu).toBeFocused()
  await (await openNavigation(page)).getByRole('link', { name: 'Redis', exact: true }).click()
  await expect(drawer).toHaveCount(0)
  await expect(page).toHaveURL('/redis')
  await expect(title(page, 'Redis services')).toBeVisible()
})

test('a database of another tenant is not found, and opens there when the user asks', async ({
  page,
  api,
}) => {
  world(api, [orders])
  await page.goto('/postgres')
  await expect(main(page).getByRole('link', { name: 'billing' })).toBeVisible()
  await selectTenant(page, beta.id)
  await page.goto(`/postgres/${billing.id}`)
  await expect(title(page, 'This database was not found in Beta')).toBeVisible()
  await expect(main(page).getByText('billing')).toHaveCount(0)
  // The console asks only the selected tenant until the user chooses another one.
  const asked = () =>
    api
      .requestsTo('GET', postgresPath(billing.id))
      .map((request) => request.headers['x-pole-tenant-id'])
  expect(new Set(asked())).toEqual(new Set([beta.id]))

  await main(page).getByRole('button', { name: 'Open in Alpha' }).click()
  await expect(title(page, 'billing')).toBeVisible()
  await expect(page).toHaveURL(`/postgres/${billing.id}`)
  await expectTenant(page, alpha.id)
  // The button that was clicked is gone, so the keyboard continues at the content.
  await expect(main(page)).toBeFocused()
})

test('a missing database stays on the screen while it is read again', async ({
  page,
  api,
  realtime,
}) => {
  await realtime.enable()
  world(api)
  api.problem('GET', postgresPath('pg-gone'), 404, { detail: 'Not found.' })
  await page.goto('/postgres/pg-gone')
  await expect(title(page, 'This database was not found in Alpha')).toBeVisible()
  const look = main(page).getByRole('button', { name: /^Open in Beta/ })
  await look.focus()
  const reads = () => api.requestsTo('GET', postgresPath('pg-gone')).length
  const before = reads()
  const held = api.holdReads()
  await realtime.reconnect()
  await expect.poll(reads).toBeGreaterThan(before)
  await expect(look).toBeFocused()
  await expect(main(page).getByText('Loading database…')).toHaveCount(0)
  held.release()
  await expect(look).toBeFocused()
})

test('a draft is kept between a page and a view with tabs until the user discards it', async ({
  page,
  api,
}) => {
  world(api)
  const primary = page.getByRole('navigation', { name: 'Primary' })
  await page.goto(`/postgres/${orders.id}/configuration`)
  const storage = page.getByLabel('Storage per instance (GiB)')
  await storage.fill('77')
  await main(page).getByRole('link', { name: 'Overview' }).click()
  await expect(unsaved(page)).toHaveCount(0)
  await main(page)
    .getByRole('link', { name: /^Configuration/ })
    .click()
  await expect(storage).toHaveValue('77')
  await primary.getByRole('link', { name: 'Redis', exact: true }).click()
  await expect(unsaved(page)).toContainText('Your changes in orders will be lost.')
  await unsaved(page).getByRole('button', { name: 'Cancel' }).click()
  await expect(storage).toHaveValue('77')
  await primary.getByRole('link', { name: 'Redis', exact: true }).click()
  await unsaved(page).getByRole('button', { name: 'Discard and continue' }).click()

  await main(page).getByRole('link', { name: redis.name }).click()
  await page.getByRole('tab', { name: 'Configuration' }).click()
  await page.getByLabel('Compute profile').selectOption(availableComputeProfile.id)
  await primary.getByRole('link', { name: 'PostgreSQL', exact: true }).click()
  await expect(unsaved(page)).toContainText(redis.name)
  await unsaved(page).getByRole('button', { name: 'Discard and continue' }).click()
  await expect(title(page, 'PostgreSQL databases')).toBeVisible()
})

test('Back and Forward between two databases ask about a draft', async ({ page, api }) => {
  world(api)
  // Two resource pages are neighbours in the history when a link leads from one to the other.
  const open = async (id: string) =>
    page.evaluate((address) => {
      const link = document.createElement('a')
      link.href = address
      document.querySelector('main')!.append(link)
      link.click()
      link.remove()
    }, `/postgres/${id}`)
  await page.goto(`/postgres/${orders.id}`)
  await expect(title(page, 'orders')).toBeVisible()
  await open(billing.id)
  await expect(title(page, 'billing')).toBeVisible()
  await main(page).getByRole('link', { name: 'Configuration' }).click()
  const storage = page.getByLabel('Storage per instance (GiB)')
  await storage.fill('77')
  // The browser itself asks about its Back and Forward buttons.
  const questions: string[] = []
  let answer = false
  page.on('dialog', async (dialog) => {
    questions.push(dialog.message())
    await (answer ? dialog.accept() : dialog.dismiss())
  })
  await page.goBack()
  await expect(page).toHaveURL(`/postgres/${billing.id}`)
  expect(questions).toEqual([])
  await page.goBack()
  await expect(page).toHaveURL(`/postgres/${billing.id}`)
  await expect(title(page, 'billing')).toBeVisible()
  expect(questions).toEqual(['Discard unsaved changes and leave this page?'])
  answer = true
  await page.goBack()
  await expect(title(page, 'orders')).toBeVisible()

  await main(page).getByRole('link', { name: 'Configuration' }).click()
  await expect(storage).not.toHaveValue('77')
  await page.goBack()
  await page.goForward()
  await storage.fill('88')
  await open(billing.id)
  await expect(unsaved(page)).toContainText('Your changes in orders will be lost.')
})

test('a created database replaces the form in the history', async ({ page, api }) => {
  world(api)
  api.json('GET', '/api/v1/deployment-targets/available', [availableDeploymentTarget])
  api.json('POST', '/api/v1/postgres', orders, 202)
  await page.goto('/postgres')
  await main(page).getByRole('link', { name: 'New PostgreSQL' }).click()
  await page.getByLabel('Name', { exact: true }).fill('orders')
  await page.getByLabel('Database password').fill('not-a-real-value')
  await page.getByRole('button', { name: 'Create PostgreSQL' }).click()
  await expect(page).toHaveURL(`/postgres/${orders.id}`)
  await expect(title(page, 'orders')).toBeVisible()
  await expect(unsaved(page)).toHaveCount(0)
  await page.goBack()
  await expect(page).toHaveURL('/postgres')
  await expect(title(page, 'PostgreSQL databases')).toBeVisible()
})

test('the parts of a resource that opens in tabs do not touch each other', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(`/redis/${redis.id}`)
  await expect(title(page, redis.name)).toBeVisible()
  const boxes = await Promise.all(
    [
      page.getByTestId('workspace-tabs'),
      main(page).locator('.ui-page-header').filter({ visible: true }),
      page.getByTestId('section-tabs').filter({ visible: true }),
      main(page).getByRole('tabpanel', { name: 'Overview' }).locator('> .panel').first(),
      main(page).getByRole('tabpanel', { name: 'Overview' }).locator('> .panel').nth(1),
    ].map(async (part) => (await part.boundingBox())!),
  )
  for (const [index, box] of boxes.slice(1).entries())
    expect(box.y - boxes[index].y - boxes[index].height, `above part ${index + 1}`).toBeGreaterThan(
      12,
    )
})
