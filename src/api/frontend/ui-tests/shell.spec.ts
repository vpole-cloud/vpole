// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Canonical UI test: the test states what the API answers, then checks what the console shows and sends.
import { authCalls, expect, test } from './support/fixtures'
import { expectFitsViewport, mobile } from './support/layout'
import { ada, alpha, beta, emptyOverview, memberOf } from './support/world'

test('switching tenant scopes every following request to the selected tenant', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(ada)
  memberOf(api, alpha, beta)
  emptyOverview(api)

  await page.goto('/')
  await expect(page.getByLabel('Tenant')).toHaveValue(alpha.id)
  await expect.poll(() => api.requestsTo('GET', '/api/v1/web-services').length).toBeGreaterThan(0)

  await page.getByLabel('Tenant').selectOption(beta.id)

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

test('a signed-out visitor previews the overview and must sign in for tenant views', async ({
  page,
  api,
}) => {
  await page.goto('/')
  await expect(page.getByText('Guest mode')).toBeVisible()

  await page.goto('/?view=gitops')
  await expect(page.getByText('Sign in to continue.')).toBeVisible()
  await page.getByRole('main').getByRole('button', { name: 'Log in' }).click()

  expect(await authCalls(page)).toEqual(['login'])
  expect(api.requests).toEqual([])
})

test('a user without tenants is told how to get access', async ({ page, api, signIn }) => {
  await signIn(ada)
  memberOf(api)

  await page.goto('/')

  await expect(page.getByText('No tenant access')).toBeVisible()
  await expect(
    page.getByText('Ask a tenant owner or administrator for an invitation.'),
  ).toBeVisible()
})

test('a failed tenant list shows the reason the API gave', async ({ page, api, signIn }) => {
  await signIn(ada)
  api.problem('GET', '/api/v1/tenants', 503, { detail: 'Tenant directory is unavailable.' })

  await page.goto('/')

  await expect(page.getByText('Tenant directory is unavailable.')).toBeVisible()
})

test('a link to a tenant the user cannot access asks for another tenant', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(ada)
  memberOf(api, alpha)

  await page.goto('/?view=gitops&tenant=tenant-unknown')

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

  await expect(page.getByLabel('Tenant')).toHaveValue(alpha.id)
  await expectFitsViewport(page)
})
