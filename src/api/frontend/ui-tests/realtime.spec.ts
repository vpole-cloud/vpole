// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The console's reaction to the realtime hub, driven through the fake hub in src/test/uiTestRealtime.ts.
import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { resourceGroup, webService } from './support/resources'
import { ada, alpha, beta, memberOf, page as pageOf } from './support/world'
import { selectTenant } from './support/shell'

const services = '/api/v1/web-services'
const applications = resourceGroup('group-apps', { name: 'Applications' })
const checkout = webService('svc-checkout', applications, { name: 'checkout' })
const billing = webService('svc-billing', applications, { name: 'billing' })

const inventory = (api: FakePoleApi, items: () => unknown[]) =>
  api.on('GET', services, (request) => ({ body: pageOf(request, items()) }))
const reads = (api: FakePoleApi, tenantId = alpha.id) =>
  api
    .requestsTo('GET', services)
    .filter((request) => request.headers['x-pole-tenant-id'] === tenantId).length

/** Waits until `count` stops changing for a second, then returns it. */
const settled = async (page: Page, count: () => number) => {
  let previous = count()
  for (;;) {
    await page.waitForTimeout(1000)
    if (count() === previous) return previous
    previous = count()
  }
}

test.beforeEach(async ({ api, signIn, realtime }) => {
  await signIn(ada)
  await realtime.enable()
  api.on('GET', '/api/v1/resource-groups', (request) => ({ body: pageOf(request, [applications]) }))
})

test('a change for the active tenant refreshes the inventory it covers', async ({
  page,
  api,
  realtime,
}) => {
  memberOf(api, alpha)
  let items = [checkout]
  inventory(api, () => items)

  await page.goto('/web-services')
  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect
    .poll(() => realtime.subscriptions())
    .toContainEqual({ topic: 'web-services', tenantId: alpha.id })

  items = [checkout, billing]
  await realtime.change({ topic: 'web-services', tenantId: alpha.id, resourceId: billing.id })

  await expect(page.getByTestId(`resource-row-${billing.id}`)).toBeVisible()
})

test('a change for another tenant is ignored', async ({ page, api, realtime }) => {
  memberOf(api, alpha)
  inventory(api, () => [checkout])

  await page.goto('/web-services')
  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  // Subscribing re-reads covered data once; wait for that to finish.
  const before = await settled(page, () => reads(api))

  await realtime.change({ topic: 'web-services', tenantId: beta.id })
  expect(await settled(page, () => reads(api))).toBe(before)

  // The same change for the active tenant does refresh, so the silence above is meaningful.
  await realtime.change({ topic: 'web-services', tenantId: alpha.id })
  await expect.poll(() => reads(api)).toBeGreaterThan(before)
})

test('subscriptions follow the selected tenant and never mix tenants', async ({
  page,
  api,
  realtime,
}) => {
  memberOf(api, alpha, beta)
  inventory(api, () => [checkout])

  await page.goto('/web-services')
  await expect
    .poll(() => realtime.subscriptions())
    .toContainEqual({ topic: 'web-services', tenantId: alpha.id })
  await selectTenant(page, beta.id)

  await expect
    .poll(() => realtime.subscriptions())
    .toContainEqual({ topic: 'web-services', tenantId: beta.id })
  const tenants = (await realtime.subscriptions()).map((subscription) => subscription.tenantId)
  expect(tenants.filter((tenant) => tenant !== undefined && tenant !== beta.id)).toEqual([])
})

test('a reconnection re-reads what may have changed while disconnected', async ({
  page,
  api,
  realtime,
}) => {
  memberOf(api, alpha)
  let items = [checkout]
  inventory(api, () => items)

  await page.goto('/web-services')
  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect.poll(() => realtime.subscriptions()).not.toEqual([])

  items = [checkout, billing]
  await realtime.reconnect()

  await expect(page.getByTestId(`resource-row-${billing.id}`)).toBeVisible()
})

test('revoked tenant access removes the tenant from the console at once', async ({
  page,
  api,
  realtime,
}) => {
  memberOf(api, alpha)
  inventory(api, () => [checkout])

  await page.goto('/web-services')
  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  memberOf(api)
  await realtime.revokeAccess(alpha.id)

  await expect(page.getByRole('heading', { name: 'You have no tenant yet' })).toBeVisible()
  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toHaveCount(0)
})
