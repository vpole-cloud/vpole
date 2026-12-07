// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { resourceGroup, webService } from './support/resources'
import { ada, alpha, beta, memberOf, page as pageOf } from './support/world'

const services = '/api/v1/web-services'
const groups = '/api/v1/resource-groups'
const applications = resourceGroup('group-apps', { name: 'Applications', resourceCount: 1 })
const checkout = webService('svc-checkout', applications, { name: 'checkout' })
const catalog = '/?view=web-services'

const inventory = (
  api: FakePoleApi,
  items: ReturnType<typeof webService>[],
  totalCount = items.length,
) => api.on('GET', services, (request) => ({ body: { ...pageOf(request, items), totalCount } }))

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  api.on('GET', groups, (request) => ({ body: pageOf(request, [applications]) }))
})

test('the inventory lists each service with its group and image', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])

  await page.goto(catalog)

  const row = page.getByTestId(`resource-row-${checkout.id}`)
  await expect(row.getByRole('link', { name: 'checkout' })).toBeVisible()
  await expect(row).toContainText('Applications')
  await expect(row).toContainText('library/nginx')
  await expect(page.getByText('1 service', { exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: 'New service' })).toBeEnabled()
})

test('a viewer cannot create or delete services', async ({ page, api }) => {
  memberOf(api, { ...beta, isDefault: true })
  inventory(api, [checkout])

  await page.goto(catalog)

  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect(page.getByRole('button', { name: 'New service' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Delete checkout' })).toBeDisabled()
})

test('an empty tenant is invited to create its first service', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [])

  await page.goto(catalog)

  await expect(page.getByText('No web services yet.')).toBeVisible()
  await expect(page.getByText('Create your first service using a container image.')).toBeVisible()
})

test('a search sends the term and reports no matches', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.on('GET', services, (request) =>
    request.query.get('search')
      ? { body: pageOf(request, []) }
      : { body: pageOf(request, [checkout]) },
  )

  await page.goto(catalog)
  await page.getByRole('textbox', { name: 'Search' }).fill('  billing  ')
  await page.getByRole('button', { name: 'Search', exact: true }).click()

  await expect(page.getByText('No matching services.')).toBeVisible()
  const searched = api.requestsTo('GET', services).at(-1)!
  expect(searched.query.get('search')).toBe('billing')
  expect(searched.query.get('pageNumber')).toBe('1')
})

test('a failed inventory can be retried', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.problem('GET', services, 503, { detail: 'Inventory is unavailable.' }, 1)

  await page.goto(catalog)
  await expect(page.getByText('Unable to load web services.')).toBeVisible()
  await page.getByRole('button', { name: 'Retry inventory' }).click()

  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect(page.getByText('Unable to load web services.')).toHaveCount(0)
})

test('paging requests the next page of services', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout], 20)

  await page.goto(catalog)
  // The resource tree beside the inventory pages separately.
  await page.getByRole('main').getByRole('button', { name: 'Next page' }).click()

  await expect
    .poll(() => api.requestsTo('GET', services).map((request) => request.query.get('pageNumber')))
    .toContain('2')
})

test('deleting a service asks for confirmation and removes it', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.json('DELETE', `${services}/${checkout.id}`, { id: checkout.id, deployments: [] }, 202)

  await page.goto(catalog)
  await page.getByRole('button', { name: 'Delete checkout' }).click()
  inventory(api, [])
  await page
    .getByRole('dialog', { name: 'Delete checkout?' })
    .getByRole('button', { name: 'Delete service' })
    .click()

  await expect(page.getByText('No web services yet.')).toBeVisible()
  expect(api.requestsTo('DELETE', `${services}/${checkout.id}`)).toHaveLength(1)
})

test('a failed deletion keeps the dialog open with the reason', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.problem('DELETE', `${services}/${checkout.id}`, 409, {
    detail: 'The service has active deployments.',
  })

  await page.goto(catalog)
  await page.getByRole('button', { name: 'Delete checkout' }).click()
  const dialog = page.getByRole('dialog', { name: 'Delete checkout?' })
  await dialog.getByRole('button', { name: 'Delete service' }).click()

  await expect(dialog.getByText('Deletion failed.')).toBeVisible()
  await expect(dialog.getByText('The service has active deployments.')).toBeVisible()
})

for (const theme of ['light', 'dark'] as const)
  test(`long service names fit a phone and stay readable in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await page.setViewportSize(mobile)
    await useTheme(page, theme)
    memberOf(api, alpha)
    const long = webService('svc-long', applications, {
      name: 'payments-'.repeat(6) + 'gateway',
      spec: {
        ...checkout.spec,
        image: {
          server: 'registry.example.com',
          name: 'team/'.repeat(10) + 'image',
          tag: 'v'.repeat(60),
        },
      },
    })
    inventory(api, [long, checkout])

    await page.goto(catalog)
    await expect(page.getByTestId(`resource-row-${long.id}`)).toBeVisible()

    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })
