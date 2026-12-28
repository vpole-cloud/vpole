// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { attachFakeApi } from './support/playwrightApi'
import {
  availableStorageProfile,
  redisService,
  resourceGroup,
  running,
  serviceWorkspace,
} from './support/resources'
import { ada, alpha, beta, emptyOverview, memberOf, page as pageOf } from './support/world'
import { expectTenant, selectTenant } from './support/shell'

const group = resourceGroup('group-data', { name: 'Customer data' })
const redis = redisService('rd-sessions', group, { name: 'sessions-cache' })
const redisPath = `/api/v1/redis-services/${redis.id}`

const world = (api: FakePoleApi) => {
  memberOf(api, alpha, { ...beta, role: 'Owner' })
  emptyOverview(api)
  serviceWorkspace(api, group, [])
  api.on('GET', '/api/v1/redis-services', (request) => ({
    body: pageOf(request, request.headers['x-pole-tenant-id'] === alpha.id ? [redis] : []),
  }))
  api.json('GET', redisPath, redis)
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  running(api, 'pole/redis', redis, group.id, [redis.placement])
}
const service = (page: Page) => page.getByRole('main').getByRole('link', { name: redis.name })
const section = (page: Page, name: string) =>
  page.getByRole('main').getByRole('link', { name, exact: true })
const heading = (page: Page) =>
  page.getByRole('main').getByRole('heading', { name: redis.name, exact: true }).first()

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('a resource address survives a reload, and Back and Forward follow it', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto('/redis')
  await service(page).click()
  await expect(page).toHaveURL(`/redis/${redis.id}`)
  await expect(heading(page)).toBeVisible()
  await section(page, 'Configuration').click()
  await expect(page).toHaveURL(`/redis/${redis.id}/configuration`)

  await page.reload()
  await expect(section(page, 'Configuration')).toHaveAttribute('aria-current', 'page')

  await page.goBack()
  await expect(section(page, 'Overview')).toHaveAttribute('aria-current', 'page')
  await page.goBack()
  await expect(page).toHaveURL('/redis')
  await expect(service(page)).toBeVisible()
  await page.goForward()
  await expect(heading(page)).toBeVisible()
})

test('each browser tab keeps its own tenant, and a link opens in the tenant it was clicked in', async ({
  page: tabA,
  api,
  context,
}) => {
  // The fixtures prepare one page; every tab here shares its storage, session and fake API.
  await attachFakeApi(context, api)
  await context.addInitScript((identity) => {
    window.__POLE_UI_TEST__ = { identity }
  }, ada)
  world(api)
  await tabA.goto('/redis')
  await expect(service(tabA)).toBeVisible()

  const tabB = await context.newPage()
  await tabB.goto('/redis')
  await selectTenant(tabB, beta.id)
  await expect(service(tabB)).toHaveCount(0)
  await expectTenant(tabB, beta.id)

  await tabA.reload()
  await expectTenant(tabA, alpha.id)
  await expect(service(tabA)).toBeVisible()
  await tabB.reload()
  await expectTenant(tabB, beta.id)

  // The reload above made Beta the tenant of the tab used last. Returning to A changes that.
  await tabA.bringToFront()
  await tabA.evaluate(() => window.dispatchEvent(new Event('focus')))
  const [opened] = await Promise.all([
    context.waitForEvent('page'),
    service(tabA).click({ modifiers: ['ControlOrMeta'] }),
  ])
  await expect(opened).toHaveURL(`/redis/${redis.id}`)
  await expect(heading(opened)).toBeVisible()
  await expectTenant(opened, alpha.id)
  await expect(tabA).toHaveURL('/redis')
})

test('an ordinary link cannot choose the tenant', async ({ page, api }) => {
  world(api)
  await page.goto(`/redis?tenant=${beta.id}`)
  await expectTenant(page, alpha.id)
  await expect(service(page)).toBeVisible()
})

test('an unknown address says so and leads back to the overview', async ({ page, api }) => {
  world(api)
  await page.goto('/no-such-page')
  await expect(page.getByText('Page not found.')).toBeVisible()
  await page.getByRole('link', { name: 'Open overview' }).click()
  await expect(page).toHaveURL('/')
  await expect(page.getByRole('heading', { name: 'Control plane' })).toBeVisible()
})
