// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import { resourceGroup, serviceWorkspace, webService } from './support/resources'
import { ada, alpha, groupMemberOf, page as pageOf } from './support/world'

const apps = resourceGroup('group-apps', { name: 'Applications' })
const billing = resourceGroup('group-billing', { name: 'Billing' })

// A member who may change resources in Applications and only read them in Billing.
test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  groupMemberOf(api, alpha, { [apps.id]: 'Member', [billing.id]: 'Viewer' })
})

test('services are offered for change only in the groups that allow it', async ({ page, api }) => {
  const own = webService('svc-own', apps, { name: 'checkout' })
  const other = webService('svc-other', billing, { name: 'invoices' })
  serviceWorkspace(api, apps, [own])
  api.on('GET', '/api/v1/resource-groups', (request) => ({
    body: pageOf(request, [apps, billing]),
  }))
  api.on('GET', '/api/v1/web-services', (request) => ({ body: pageOf(request, [own, other]) }))

  await page.goto('/?view=web-services')

  await expect(page.getByRole('button', { name: 'Delete checkout' })).toBeEnabled()
  await expect(page.getByRole('button', { name: 'Delete invoices' })).toBeDisabled()
  await page.getByRole('button', { name: 'New service' }).click()
  const group = page.getByRole('combobox', { name: 'Resource group' })
  await expect(group.getByRole('option', { name: 'Applications' })).toBeAttached()
  await expect(group.getByRole('option', { name: 'Billing' })).toHaveCount(0)
})

for (const [view, title] of [
  ['domains', 'Domains'],
  ['gitops', 'GitOps sources'],
  ['integrations', 'Integrations'],
  ['members', 'Members'],
]) {
  test(`${title} explains that it covers the whole tenant`, async ({ page, api }) => {
    api.on('GET', '/api/v1/resource-groups', (request) => ({ body: pageOf(request, [apps]) }))

    await page.goto(`/?view=${view}`)

    await expect(page.getByText(`${title} unavailable`)).toBeVisible()
    await expect(page.getByText('This view covers the whole tenant.')).toBeVisible()
  })
}

test('hostnames refresh without the domain hints that need a tenant-wide role', async ({
  page,
  api,
}) => {
  const own = webService('svc-own', apps, { name: 'checkout' })
  serviceWorkspace(api, apps, [own])
  const hostnames = `/api/v1/web-services/${own.id}/deployments/${own.deployments[0].deploymentId}/hostnames`
  const reads = () => api.requestsTo('GET', hostnames).length
  await page.clock.install()

  await page.goto(`/?view=web-services&resource=${own.id}&tenant=${alpha.id}&section=domains`)
  await expect(page.getByRole('heading', { name: 'Domains and hostnames' })).toBeVisible()
  await expect.poll(reads).toBeGreaterThan(0)
  await page.clock.runFor(5000)
  const before = reads()
  await page.clock.runFor(20000)

  await expect.poll(reads).toBeGreaterThan(before)
})

test('a Secret can be created only in the groups that allow it', async ({ page, api }) => {
  api.on('GET', '/api/v1/resource-groups', (request) => ({
    body: pageOf(request, [apps, billing]),
  }))
  api.json('GET', '/api/v1/secrets', { items: [], nextCursor: null })
  api.json('GET', `/api/v1/resource-groups/${apps.id}/isolation-scopes`, [])

  await page.goto('/?view=secrets')
  await page.getByRole('button', { name: 'New Secret' }).click()

  const group = page.getByRole('combobox', { name: 'Resource group' })
  await expect(group.getByRole('option', { name: 'Applications' })).toBeAttached()
  await expect(group.getByRole('option', { name: 'Billing' })).toHaveCount(0)
})

test('a reader of every group is not offered creation', async ({ page, api }) => {
  groupMemberOf(api, alpha, { [apps.id]: 'Viewer', [billing.id]: 'Viewer' })
  api.on('GET', '/api/v1/resource-groups', (request) => ({
    body: pageOf(request, [apps, billing]),
  }))
  api.json('GET', '/api/v1/secrets', { items: [], nextCursor: null })

  await page.goto('/?view=secrets')

  await expect(page.getByRole('button', { name: 'Refresh Secrets' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'New Secret' })).toHaveCount(0)
})

test('builds stay available without the repositories of the whole tenant', async ({
  page,
  api,
}) => {
  const service = webService('svc-own', apps, { name: 'checkout' })
  serviceWorkspace(api, apps, [service])
  api.json('GET', '/api/v1/source-build-configurations', [])
  api.on('GET', '/api/v1/source-build-jobs', (request) => ({ body: pageOf(request) }))

  await page.goto(
    `/?view=web-services&resourceType=pole%2Fweb-service&resource=${service.id}&section=builds`,
  )

  await expect(page.getByText('Repositories belong to the whole tenant')).toBeVisible()
  await expect(page.getByText('No builds have run for this service.')).toBeVisible()
  await expect(page.getByRole('main').getByRole('alert')).toHaveCount(0)
  expect(api.requestsTo('GET', '/api/v1/source-repositories')).toHaveLength(0)
})
