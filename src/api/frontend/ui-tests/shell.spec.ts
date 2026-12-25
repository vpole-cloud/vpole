// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Canonical UI test: the test states what the API answers, then checks what the console shows and sends.
import { expect, test } from './support/fixtures'
import { expectFitsViewport, mobile } from './support/layout'
import { ada, alpha, beta, emptyOverview, memberOf } from './support/world'
import { expectTenant, selectTenant } from './support/shell'

test('switching tenant scopes every following request to the selected tenant', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(ada)
  memberOf(api, alpha, beta)
  emptyOverview(api)

  await page.goto('/')
  await expectTenant(page, alpha.id)
  await expect.poll(() => api.requestsTo('GET', '/api/v1/web-services').length).toBeGreaterThan(0)

  await selectTenant(page, beta.id)

  const scopes = (path: string) =>
    api.requestsTo('GET', path).map((request) => request.headers['x-pole-tenant-id'])
  await expect.poll(() => scopes('/api/v1/web-services')).toContain(beta.id)
  const switched = api.requests.findIndex(
    (request) => request.headers['x-pole-tenant-id'] === beta.id,
  )
  api.requests.forEach((request, index) => {
    const name = `${request.method} ${request.path}`
    expect(request.headers.authorization, name).toMatch(/^Bearer /)
    // Tenant discovery and access reads carry no tenant header; the route names the tenant.
    if (!request.path.startsWith('/api/v1/tenants'))
      expect(request.headers['x-pole-tenant-id'], name).toBe(index < switched ? alpha.id : beta.id)
  })
})

test('a user without tenants is told how to get access', async ({ page, api, signIn }) => {
  await signIn(ada)
  memberOf(api)

  await page.goto('/')

  await expect(page.getByRole('heading', { name: 'You have no tenant yet' })).toBeVisible()
  await expect(page.getByText('Ask an owner to invite you.')).toBeVisible()
})

test('a failed tenant list shows the reason the API gave', async ({ page, api, signIn }) => {
  await signIn(ada)
  api.problem('GET', '/api/v1/tenants', 503, { detail: 'Tenant directory is unavailable.' })

  await page.goto('/')

  await expect(page.getByRole('alert')).toHaveText('Tenant directory is unavailable.')
  await expect(page.getByText('You have no tenant yet')).toHaveCount(0)
})

test('a browser tab whose tenant the user lost asks for another tenant', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(ada)
  memberOf(api, alpha)

  await page.addInitScript(
    ([key, value]) => sessionStorage.setItem(key, value),
    [`pole.tabTenant.${ada.subject}`, 'tenant-unknown'],
  )
  await page.goto('/gitops')

  await expect(
    page.getByText('This tenant is unavailable to your account. Select an available tenant.'),
  ).toBeVisible()
  expect(api.requests.map((request) => request.headers['x-pole-tenant-id'])).not.toContain(
    'tenant-unknown',
  )
})

test('the overview fits a phone screen', async ({ page, api, signIn }) => {
  await page.setViewportSize(mobile)
  await signIn(ada)
  memberOf(api, alpha)
  emptyOverview(api)

  await page.goto('/')

  await expectTenant(page, alpha.id)
  await expectFitsViewport(page)
})
