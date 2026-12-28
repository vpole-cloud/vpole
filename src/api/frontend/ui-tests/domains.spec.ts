// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The layout of these pages in both themes is covered with those of Secrets in secrets.spec.ts.
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import { desktop, expectFitsViewport, mobile } from './support/layout'
import {
  domainZone,
  hostnameUsage,
  listedZone,
  resourceGroup,
  serviceWorkspace,
  webService,
} from './support/resources'
import { ada, alpha, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const checkout = webService('svc-checkout', group, { name: 'checkout' })
const zone = { ...domainZone, id: 'zone-shop', label: 'shop', domain: 'shop.example.com' }
const root = `/api/v1/domain-zones/${zone.id}`

/** A tenant whose zone "shop" has these many addresses. */
const world = (api: FakePoleApi, addressCount: number) => {
  let zones = [listedZone(zone, addressCount)]
  memberOf(api, alpha)
  serviceWorkspace(api, group, [checkout])
  api.on('GET', '/api/v1/domain-zones', () => ({ body: zones }))
  api.json('GET', root, zone)
  api.on('GET', `${root}/bindings`, (request) => {
    const pageNumber = Number(request.query.get('pageNumber') ?? 1)
    const pageSize = Number(request.query.get('pageSize') ?? 50)
    const items = Array.from({ length: addressCount }, (_, index) => {
      const usage = hostnameUsage(checkout, group)
      const relativeName = `a${String(index).padStart(2, '0')}`
      return {
        ...usage,
        binding: {
          ...usage.binding,
          id: `binding-${index}`,
          tenantDomainZoneId: zone.id,
          relativeName,
          hostname: `${relativeName}.${zone.domain}`,
        },
      }
    }).slice((pageNumber - 1) * pageSize, pageNumber * pageSize)
    return { body: { items, totalCount: addressCount, pageNumber, pageSize } }
  })
  api.on('POST', '/api/v1/domain-zones', () => ({ status: 201, body: zone }))
  api.on('DELETE', root, () => {
    zones = []
    return { status: 204 }
  })
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('the keyboard is enough to reserve a zone, and Back leaves its page', async ({
  page,
  api,
}) => {
  world(api, 0)
  const main = page.getByRole('main')
  await page.goto('/domains')
  await main.getByRole('link', { name: 'Reserve zone' }).focus()
  await page.keyboard.press('Enter')
  await main.getByLabel('Name', { exact: true }).focus()
  await page.keyboard.type('shop')
  await expect(main.getByText('Technical name shop.')).toBeVisible()
  await page.keyboard.press('Enter')

  await expect(page).toHaveURL(`/domains/${zone.id}`)
  await expect(main.getByRole('heading', { name: zone.domain, exact: true })).toBeVisible()
  const [{ body }] = api.requestsTo('POST', '/api/v1/domain-zones')
  expect(body).toEqual({ label: 'shop', technicalName: 'shop' })
  await page.goBack()
  await expect(page).toHaveURL('/domains')
})

test('a phone shows the service and its group under the address, a desktop in columns', async ({
  page,
  api,
}) => {
  world(api, 2)
  const table = page.getByRole('region', { name: 'Addresses' }).getByRole('table')
  const row = table.getByRole('row').nth(1)
  await page.setViewportSize(desktop)
  await page.goto(`/domains/${zone.id}`)
  await expect(row.getByRole('cell')).toHaveText([
    /^a00\.shop\.example\.com/,
    'checkout',
    'Deployed',
    'Applications',
    'This tenant',
  ])
  await expect(row.getByRole('link', { name: 'checkout' })).toHaveCount(1)

  await page.setViewportSize(mobile)
  await expect(row.getByRole('cell')).toHaveCount(3)
  await expect(row.getByRole('cell').first()).toContainText('checkout in Applications')
  await expect(row.getByRole('link', { name: 'checkout' })).toHaveCount(1)
  await expectFitsViewport(page)
  // Nothing of the address, its service or its state is behind the edge of the table.
  expect(
    await table.evaluate((element) => element.scrollWidth - element.parentElement!.clientWidth),
  ).toBeLessThanOrEqual(0)
})

test('the page of the addresses survives a reload and Back', async ({ page, api }) => {
  world(api, 10)
  const addresses = page.getByRole('region', { name: 'Addresses' }).first()
  await page.goto(`/domains/${zone.id}`)
  await expect(addresses.getByText('a00.shop.example.com')).toBeVisible()
  await addresses.getByRole('button', { name: 'Next page' }).click()
  await expect(addresses.getByText('a09.shop.example.com')).toBeVisible()
  await page.reload()
  await expect(addresses.getByText('a09.shop.example.com')).toBeVisible()
  await page.goBack()
  await expect(addresses.getByText('a00.shop.example.com')).toBeVisible()
})

test('a zone goes only without addresses, and the list says that it is gone', async ({
  page,
  api,
}) => {
  world(api, 0)
  await page.goto(`/domains/${zone.id}`)
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Remove zone' }).click()
  const dialog = page.getByRole('dialog')
  await expect(dialog).toContainText('No address uses this zone.')
  await dialog.getByRole('button', { name: 'Remove zone' }).click()
  await expect(page).toHaveURL('/domains')
  await expect(page.getByText('shop.example.com is not reserved any more.')).toBeVisible()
  await expect(page.getByRole('main').getByText('No domain zones yet')).toBeVisible()
  expect(api.requestsTo('DELETE', root)).toHaveLength(1)
})
