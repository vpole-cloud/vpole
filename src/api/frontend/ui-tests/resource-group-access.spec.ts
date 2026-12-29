// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import {
  oneRelease,
  resourceGroup,
  running,
  serviceWorkspace,
  webService,
} from './support/resources'
import { buildConfiguration, sourceRepository } from './support/sourceBuilds'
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

  api.json('GET', `/api/v1/web-services/${other.id}`, other)
  api.json('GET', `/api/v1/resource-groups/${billing.id}`, billing)
  api.on('GET', `/api/v1/resource-groups/${billing.id}/connections`, (request) => ({
    body: pageOf(request),
  }))
  oneRelease(api, other)
  running(api, 'pole/web-service', other, billing.id, [other.placement])

  await page.goto('/web-services')
  await page.getByRole('link', { name: 'checkout' }).click()
  await page.getByRole('button', { name: 'More actions' }).click()
  await expect(page.getByRole('menuitem', { name: 'Delete service' })).toBeVisible()
  await page.goto(`/web-services/${other.id}`)
  await expect(page.getByRole('heading', { name: 'invoices', level: 1 })).toBeVisible()
  await expect(page.getByRole('button', { name: 'More actions' })).toHaveCount(0)

  await page.goto('/web-services')
  await page.getByRole('link', { name: 'New service' }).click()
  const group = page.getByRole('combobox', { name: 'Resource group' })
  await expect(group.getByRole('option', { name: 'Applications' })).toBeAttached()
  await expect(group.getByRole('option', { name: 'Billing' })).toHaveCount(0)
})

const tenantWide =
  /^\/api\/v1\/(domain-zones|gitops|git-provider|source-|audit-records|tenants\/[^/]+\/(members|invitations))/
for (const [view, title] of [
  ['domains', 'Domain zones'],
  ['domains/zone-1', 'Domain zones'],
  ['gitops', 'GitOps sources'],
  ['integrations', 'Integrations'],
  ['members', 'Members'],
]) {
  test(`/${view} explains that it covers the whole tenant`, async ({ page, api }) => {
    api.on('GET', '/api/v1/resource-groups', (request) => ({ body: pageOf(request, [apps]) }))
    // Until the access of the reader is known, the view loads and the API decides.
    api.problem('GET', tenantWide, 403, { detail: 'This needs a role in the whole tenant.' })

    await page.goto(`/${view}`)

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
  const hostnames = `/api/v1/web-services/${own.id}/hostnames`
  const reads = () => api.requestsTo('GET', hostnames).length
  await page.clock.install()

  await page.goto(`/web-services/${own.id}/configuration`)
  await expect(page.getByRole('heading', { name: 'Domains', exact: true })).toBeVisible()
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

  await page.goto('/secrets')
  await page.getByRole('link', { name: 'New secret' }).click()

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

  await page.goto('/secrets')

  await expect(
    page.getByText('Your access lets you view secrets, but not create them.'),
  ).toBeVisible()
  await expect(page.getByRole('link', { name: 'New secret' })).toHaveCount(0)
})

test('builds stay available without the repositories of the whole tenant', async ({
  page,
  api,
}) => {
  const service = webService('svc-own', apps, { name: 'checkout' })
  const configuration = buildConfiguration(service, sourceRepository(), {
    recipe: { dockerfile: 'FROM scratch' },
  })
  serviceWorkspace(api, apps, [
    {
      ...service,
      spec: {
        ...service.spec,
        imageAuthority: {
          mode: 'DeliveredSourceBuild',
          configurationId: configuration.id,
          jobId: null,
          generation: 1,
          digest: null,
        },
      },
    },
  ])
  api.json('GET', '/api/v1/source-build-configurations', [configuration])
  api.on('GET', '/api/v1/source-build-jobs', (request) => ({ body: pageOf(request) }))

  await page.goto('/web-services')
  // The console offers creation only when it knows the access; before that it may ask for the repositories.
  await expect(page.getByRole('link', { name: 'New service' })).toBeVisible()
  await page.getByRole('link', { name: 'checkout' }).click()
  await page
    .getByRole('navigation', { name: 'checkout sections' })
    .getByRole('link', { name: 'Configuration' })
    .click()

  const settings = page.locator('.settings')
  await expect(settings.getByText('Not shown to you')).toHaveCount(2)
  await expect(settings).toContainText(configuration.technicalName)
  await expect(page.getByRole('button', { name: 'Deploy latest commit' })).toBeEnabled()
  await expect(page.getByRole('main').getByRole('alert')).toHaveCount(0)
  expect(api.requestsTo('GET', '/api/v1/source-repositories')).toHaveLength(0)
})
