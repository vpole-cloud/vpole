// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { computeProfile } from '../src/test/computeProfile'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectTextInsideViewport,
  mobile,
  useTheme,
} from './support/layout'
import { deploymentTarget, storageProfile } from './support/resources'
import { openNavigation } from './support/shell'
import { ada, alpha, emptyOverview, memberOf } from './support/world'

const administrator = { ...ada, roles: ['pole-platform-admin'] }
const catalog = '/api/v1/platform/compute-profiles'
const long = 'Memory optimized profile for very large analytical databases of the whole company'
const medium = {
  ...computeProfile,
  id: 'medium',
  technicalName: 'medium',
  displayName: 'Medium',
  isDefault: false,
}
const profiles = [
  computeProfile,
  medium,
  {
    ...medium,
    id: 'long',
    technicalName: 'long-' + 'name'.repeat(14),
    displayName: long,
    isEnabled: false,
    tenantAccess: { kind: 'selected-tenants', tenantIds: ['tenant-a', 'tenant-b'] },
  },
]
const computeProfiles = (api: FakePoleApi) => {
  api.on('GET', catalog, ({ query }) => ({
    body: {
      items: profiles.slice(0, Number(query.get('pageSize'))),
      pageNumber: Number(query.get('pageNumber')),
      pageSize: Number(query.get('pageSize')),
      totalCount: profiles.length,
    },
  }))
  for (const profile of profiles) {
    api.json('GET', `${catalog}/${profile.id}`, profile)
    api.json('GET', `${catalog}/${profile.id}/usage`, {
      resources: 12,
      tenants: 3,
      deletedResources: 2,
    })
  }
  api.json('GET', '/api/v1/platform/deployment-targets', [deploymentTarget])
  api.json('GET', '/api/v1/platform/storage/profiles', [storageProfile])
  api.json('GET', '/api/v1/platform/storage/storage-classes', [])
}
const main = (page: Page) => page.getByRole('main')

test('an administrator without a tenant starts in the area, and no request names a tenant', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  api.json('GET', '/api/v1/tenants', [])
  computeProfiles(api)

  await page.goto('/')

  await expect(page).toHaveURL('/admin/cluster')
  await expect(page).toHaveTitle('Cluster · Administration · vPole')
  const menu = page.getByRole('navigation', { name: 'Primary' })
  await menu.getByRole('link', { name: 'Compute profiles' }).click()
  await main(page).getByRole('link', { name: 'Medium' }).click()
  await expect(main(page)).toContainText('12 resources in 3 tenants use it.')
  await expect(menu).not.toContainText('Back to')
  for (const { headers } of api.requests) expect(headers['x-pole-tenant-id']).toBeUndefined()
})

test('the area keeps the place in the tenant, and leads back to it', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  memberOf(api, alpha)
  emptyOverview(api)
  computeProfiles(api)

  await page.goto('/web-services?search=shop')
  const menu = page.getByRole('navigation', { name: 'Primary' })
  await menu.getByRole('link', { name: 'Administration' }).click()
  await expect(page).toHaveURL('/admin/cluster')
  await expect(menu.getByRole('link', { name: 'Web services' })).toHaveCount(0)
  await menu.getByRole('link', { name: 'Back to Alpha' }).click()
  await expect(page).toHaveURL('/web-services?search=shop')
})

test('the entry of the area stays in sight in the menu of a tenant on a phone', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  memberOf(api, alpha)
  emptyOverview(api)
  // Lower than the menu, so its entries scroll.
  await page.setViewportSize({ width: mobile.width, height: 600 })

  await page.goto('/')
  const menu = await openNavigation(page)
  const entry = menu.getByRole('link', { name: 'Administration' })
  await expect(entry).toBeInViewport({ ratio: 1 })
  await menu.getByRole('link', { name: 'Activity' }).scrollIntoViewIfNeeded()
  await expect(entry).toBeInViewport({ ratio: 1 })
})

for (const theme of ['light', 'dark'] as const)
  test(`the pages of compute profiles fit desktop and phone in the ${theme} theme`, async ({
    page,
    api,
    signIn,
  }) => {
    await signIn(administrator)
    memberOf(api, alpha)
    computeProfiles(api)
    await useTheme(page, theme)
    const pages: [address: string, shown: string][] = [
      ['/admin/compute-profiles', long],
      ['/admin/compute-profiles/long', '12 resources in 3 tenants use it.'],
      ['/admin/compute-profiles/new?from=long', '2 selected tenants, as in'],
    ]
    for (const [address, shown] of pages) {
      await page.goto(address)
      await expect(main(page)).toContainText(shown)
      for (const viewport of [desktop, mobile]) {
        await page.setViewportSize(viewport)
        await expectFitsViewport(page)
        await expectTextInsideViewport(main(page).getByRole('heading'))
        await expectReadableText(main(page))
      }
    }
    await page.goto('/admin/compute-profiles/medium')
    await page.getByRole('button', { name: 'More actions' }).click()
    await page.getByRole('menuitem', { name: 'Delete profile' }).click()
    const refusal = page.getByRole('dialog', { name: 'Medium cannot be deleted' })
    await expect(refusal).toContainText('2 of them are deleted but still kept.')
    await expectFitsViewport(page)
    await expectReadableText(refusal)
  })
