// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// What a list says when it has no rows. The states themselves are covered in ResourceList.test.tsx.
import type { Locator } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  auditPage,
  auditRecord,
  redisService,
  resourceGroup,
  serviceWorkspace,
  tenantMembers,
  webService,
} from './support/resources'
import {
  ada,
  alpha,
  beta,
  emptyOverview,
  gitOpsPage,
  groupMemberOf,
  memberOf,
  page as pageOf,
} from './support/world'

const viewer = { ...beta, isDefault: true }
const apps = resourceGroup('group-apps', { name: 'Applications' })
const sessions = redisService('rd-sessions', apps, { name: 'sessions' })

/** A tenant in which nothing was created yet. */
const newTenant = (api: FakePoleApi) => {
  emptyOverview(api)
  for (const list of ['function-apps', 'postgres', 'redis-services', 'seaweedfs'])
    api.on('GET', `/api/v1/${list}`, (request) => ({ body: pageOf(request) }))
  for (const list of [
    // The create forms read the profiles before a group is chosen.
    'compute-profiles/available',
    'storage-profiles',
    'domain-zones',
    'git-provider-connections',
    'source-repositories',
    'backups/destinations',
    'backups/policies',
    'backups/archives',
  ])
    api.json('GET', `/api/v1/${list}`, [])
  for (const list of ['secrets', 'backups/operations'])
    api.json('GET', `/api/v1/${list}`, { items: [], nextCursor: null })
  api.json('GET', '/api/v1/audit-records', auditPage([]))
  tenantMembers(api)
  api.json('GET', '/api/v1/seaweedfs/capacity', { storageGb: 1, workloadInstances: 4 })
  api.on('GET', '/api/v1/gitops/sources', (request) => ({ body: gitOpsPage(request) }))
}

const lists: {
  path: string
  title: string
  purpose: string
  /** The label of the create action and the page that it opens; other lists open a form in place. */
  create?: string
  opens?: string
  refused?: string
}[] = [
  {
    path: '/resource-groups',
    title: 'No resource groups yet',
    purpose: 'A group keeps the parts of one application together.',
    create: 'New group',
    opens: '/resource-groups/new',
    refused: 'resource groups, but not create them.',
  },
  {
    path: '/web-services',
    title: 'No web services yet',
    purpose: 'A web service runs your code or a container image and can have a public address.',
    create: 'New service',
    opens: '/web-services/new',
    refused: 'web services, but not create them.',
  },
  {
    path: '/functions',
    title: 'No functions yet',
    purpose: 'Create a function from a container image with your code.',
    create: 'New function',
    opens: '/functions/new',
    refused: 'functions, but not create them.',
  },
  {
    path: '/postgres',
    title: 'No databases yet',
    purpose: 'Create a database, then connect a service to it.',
    create: 'New database',
    opens: '/postgres/new',
    refused: 'databases, but not create them.',
  },
  {
    path: '/redis',
    title: 'No Redis services yet',
    purpose: 'Create a Redis service, then connect a web service to it.',
    create: 'New Redis',
    opens: '/redis/new',
    refused: 'Redis services, but not create them.',
  },
  {
    path: '/seaweedfs',
    title: 'No SeaweedFS instances yet',
    purpose: 'SeaweedFS stores files that applications read over the S3 protocol.',
    create: 'New SeaweedFS',
    opens: '/seaweedfs/new',
    refused: 'SeaweedFS instances, but not create them.',
  },
  {
    path: '/secrets',
    title: 'No secrets yet',
    purpose: 'A secret keeps passwords and keys out of the configuration of services.',
    create: 'New secret',
    opens: '/secrets/new',
    refused: 'secrets, but not create them.',
  },
  {
    path: '/domains',
    title: 'No domain zones yet',
    purpose: 'A zone reserves a name under the domain of the cluster',
    create: 'Reserve zone',
    opens: '/domains/new',
    refused: 'domain zones, but not reserve them.',
  },
  {
    path: '/gitops',
    title: 'No GitOps sources yet',
    purpose:
      'A source connects a branch with vPole: a push to the branch changes the resources that its files describe.',
    create: 'New source',
    opens: '/gitops/new',
    refused: 'GitOps sources, but not create them.',
  },
  {
    path: '/backups',
    title: 'No databases yet',
    purpose: 'A backup keeps copies of a database in an S3 storage, so you can get its data back.',
    create: 'New database',
    opens: '/postgres/new',
    refused: 'databases, but not create them.',
  },
  {
    path: '/backups/storage',
    title: 'No storages yet',
    purpose: 'Backups go to an S3 bucket that you choose, outside the cluster.',
    create: 'Connect storage',
    opens: '/backups/storage/new',
    refused: 'storages, but not connect them.',
  },
  {
    path: '/backups/history',
    title: 'No records yet',
    purpose: 'Every copy and every restore appears here when it starts.',
  },
  {
    path: '/integrations',
    title: 'No GitHub accounts yet',
    purpose: 'Connect GitHub to build services from your repositories.',
    create: 'Connect GitHub account',
    refused: 'GitHub accounts, but not connect them.',
  },
  {
    path: '/activity',
    title: 'No actions yet',
    purpose: 'What people, Git and vPole do appears here.',
  },
]

/** A form that has its own page opens from a link, one in a dialog from a button. */
const createAction = (main: Locator, name: string) =>
  main.getByRole('button', { name, exact: true }).or(main.getByRole('link', { name, exact: true }))

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

for (const { path, title, purpose, create, opens, refused } of lists) {
  test(`${path} without content explains the next step to an owner`, async ({ page, api }) => {
    memberOf(api, alpha)
    newTenant(api)
    const main = page.getByRole('main')

    await page.goto(path)

    await expect(main.getByText(title, { exact: true })).toBeVisible()
    await expect(main.getByText(purpose)).toBeVisible()
    if (!create) return
    // The action stands in one place, so the message and the header do not compete.
    const action = createAction(main, create)
    await expect(action).toHaveCount(1)
    if (!opens) return
    await action.click()
    await expect(page).toHaveURL(opens)
  })

  if (refused)
    test(`${path} without content does not offer creation to a viewer`, async ({ page, api }) => {
      memberOf(api, viewer)
      newTenant(api)
      const main = page.getByRole('main')

      await page.goto(path)

      await expect(main.getByText(title, { exact: true })).toBeVisible()
      await expect(main.getByText(`Your access lets you view ${refused}`)).toBeVisible()
      await expect(createAction(main, create!)).toHaveCount(0)
    })
}

test('an owner of a new tenant gets from Overview to the group that a service needs', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  newTenant(api)
  const main = page.getByRole('main')

  await page.goto('/')
  await expect(main.getByRole('heading', { name: 'Welcome to Alpha' })).toBeVisible()
  await expect(main.getByText('Nothing runs here yet.')).toBeVisible()
  await expect(main.getByRole('region', { name: 'Summary' })).toHaveCount(0)
  await main.getByRole('link', { name: 'New service' }).click()

  await expect(page).toHaveURL('/web-services/new')
  await expect(main.getByText('This tenant has no resource group yet.')).toBeVisible()
  await main.getByRole('link', { name: 'Create a resource group' }).click()
  await expect(page).toHaveURL('/resource-groups/new')
})

test('Overview without web services does not say that nothing runs', async ({ page, api }) => {
  memberOf(api, alpha)
  newTenant(api)
  // A group that holds only a database.
  serviceWorkspace(api, resourceGroup('group-data', { name: 'Data', resourceCount: 1 }), [])

  await page.goto('/')

  await expect(page.getByText('No web services yet', { exact: true })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Control plane' })).toBeVisible()
  await expect(page.getByText('Nothing runs here yet.')).toHaveCount(0)
})

test('Overview that could not be read does not say that nothing runs', async ({ page, api }) => {
  memberOf(api, alpha)
  newTenant(api)
  api.problem('GET', '/api/v1/web-services', 503, { detail: 'Unavailable.' }, 1)

  await page.goto('/')

  await expect(page.getByText('Web services could not be loaded')).toBeVisible()
  await expect(page.getByText('Nothing runs here yet.')).toHaveCount(0)
  await page.getByRole('button', { name: 'Try again' }).first().click()
  await expect(page.getByText('Nothing runs here yet.')).toBeVisible()
})

test('Overview does not repeat an older answer that nothing runs', async ({ page, api }) => {
  memberOf(api, alpha)
  newTenant(api)

  await page.goto('/')
  await expect(page.getByText('Nothing runs here yet.')).toBeVisible()
  await page.getByRole('link', { name: 'Redis', exact: true }).first().click()
  await expect(page.getByText('No Redis services yet')).toBeVisible()
  // Someone else creates the first group meanwhile.
  serviceWorkspace(api, apps, [])
  const reads = api.holdReads()
  await page.getByRole('link', { name: 'Overview', exact: true }).click()
  await expect.poll(reads.count).toBeGreaterThan(0)

  await expect(page.getByRole('heading', { name: 'Control plane' })).toBeVisible()
  await expect(page.getByText('Nothing runs here yet.')).toHaveCount(0)
  await expect(page.getByText('No resource groups yet')).toHaveCount(0)
  reads.release()
  await expect(page.getByRole('main').getByText('Applications').first()).toBeVisible()
})

test('a reader of selected groups is not told that the tenant is empty', async ({ page, api }) => {
  groupMemberOf(api, alpha, { [apps.id]: 'Viewer' })
  newTenant(api)

  await page.goto('/')
  await expect(page.getByText('No web services in your groups')).toBeVisible()
  await expect(page.getByText('Nothing runs here yet.')).toHaveCount(0)

  await page.goto('/redis')
  await expect(page.getByText('No Redis services in your groups')).toBeVisible()
  await expect(
    page.getByText('You see only the resource groups that your access includes.'),
  ).toBeVisible()
})

test('a search without results offers to clear it and keeps the create action', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  newTenant(api)
  api.on('GET', '/api/v1/redis-services', (request) => ({
    body: pageOf(request, request.query.get('search') ? [] : [sessions]),
  }))

  await page.goto('/redis?search=orders')
  await expect(page.getByText('No Redis service matches “orders”')).toBeVisible()
  await expect(page.getByRole('link', { name: 'New Redis' })).toBeVisible()
  await page.getByRole('button', { name: 'Clear filters' }).click()

  await expect(page.getByTestId(`resource-row-${sessions.id}`)).toBeVisible()
  expect(new URL(page.url()).searchParams.get('search')).toBeNull()
})

test('filters of Activity that match nothing can be cleared with the form', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  newTenant(api)

  await page.goto('/activity')
  await page.getByLabel('Who').selectOption('vPole')
  await expect(page.getByText('No actions match these filters')).toBeVisible()
  await page.getByRole('button', { name: 'Clear filters' }).click()

  await expect(page.getByText('No actions yet', { exact: true })).toBeVisible()
  await expect(page.getByLabel('Who')).toHaveValue('')
  // The button is gone, so focus stays with the list instead of returning to the top of the page.
  await expect(page.locator('.resource-list')).toBeFocused()
})

test('clearing the filters of Activity leads to its newest records', async ({ page, api }) => {
  memberOf(api, alpha)
  newTenant(api)
  const service = webService('svc-orders', apps, { name: 'orders' })
  api.on('GET', '/api/v1/audit-records', (request) => {
    if (request.query.get('actorType')) return { body: auditPage([]) }
    return request.query.get('after')
      ? { body: auditPage([auditRecord(service, { id: 'older' })]) }
      : { body: auditPage([auditRecord(service, { id: 'newest' })], 'next') }
  })

  await page.goto('/activity')
  await page.getByRole('button', { name: 'Show older' }).click()
  await expect(page.getByTestId('audit-record-older')).toBeVisible()
  await page.getByLabel('Who').selectOption('vPole')
  await page.getByRole('button', { name: 'Clear filters' }).click()

  await expect(page.getByTestId('audit-record-newest')).toBeVisible()
  await expect(page.getByTestId('audit-record-older')).toHaveCount(0)
})

test('a failed search stays visible while it is tried again', async ({ page, api }) => {
  memberOf(api, alpha)
  newTenant(api)
  api.on('GET', '/api/v1/redis-services', (request) => ({ body: pageOf(request, [sessions]) }))

  await page.goto('/redis')
  await expect(page.getByTestId(`resource-row-${sessions.id}`)).toBeVisible()
  api.problem('GET', '/api/v1/redis-services', 503, { detail: 'Unavailable.' })
  await page.getByRole('textbox', { name: 'Search' }).fill('orders')
  await page.getByRole('button', { name: 'Search', exact: true }).click()
  await expect(page.getByText('Redis services could not be loaded')).toBeVisible()
  const reads = api.holdReads()
  await page.getByRole('button', { name: 'Try again' }).click()
  await expect.poll(reads.count).toBeGreaterThan(0)

  // The rows of the list without a search must not look like its result.
  await expect(page.getByText('Redis services could not be loaded')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Trying again…' })).toBeVisible()
  await expect(page.getByTestId(`resource-row-${sessions.id}`)).toHaveCount(0)
  reads.release()
  await expect(page.getByRole('button', { name: 'Try again' })).toBeVisible()
})

test('a later page that became empty leads back to the first one', async ({ page, api }) => {
  memberOf(api, alpha)
  newTenant(api)
  const secret = {
    id: 'secret-db',
    tenantId: alpha.id,
    resourceGroupId: apps.id,
    isolationScopeId: apps.defaultIsolationScopeId,
    name: 'database-credentials',
    purpose: 'Generic',
    keyNames: ['PASSWORD'],
    currentVersion: 1,
    revision: 1,
    lifecycle: 'Active',
    createdAtUtc: '2026-11-01T09:00:00Z',
    updatedAtUtc: '2026-11-01T09:00:00Z',
    missingValueKeys: [],
  }
  api.on('GET', '/api/v1/secrets', (request) => ({
    body: request.query.get('after')
      ? { items: [], nextCursor: null }
      : { items: [secret], nextCursor: 'next' },
  }))

  await page.goto('/secrets')
  await page.getByRole('button', { name: 'Next page' }).click()
  await expect(page).toHaveURL('/secrets?after=next')
  await expect(page.getByText('This page is empty')).toBeVisible()
  await page.getByRole('button', { name: 'Go to the first page' }).click()

  await expect(page.getByText('database-credentials')).toBeVisible()
  await expect(page).toHaveURL('/secrets')
})

for (const theme of ['light', 'dark'] as const)
  test(`messages of lists fit a phone and stay readable in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await useTheme(page, theme)
    memberOf(api, alpha)
    newTenant(api)
    api.problem('GET', '/api/v1/seaweedfs', 503, { detail: 'Unavailable.' })
    for (const [path, text] of [
      ['/', 'Nothing runs here yet.'],
      ['/web-services', 'No web services yet'],
      ['/redis?search=orders', 'No Redis service matches “orders”'],
      ['/seaweedfs', 'SeaweedFS instances could not be loaded'],
      ['/integrations', 'No GitHub accounts yet'],
      ['/backups', 'No databases yet'],
    ]) {
      await page.goto(path)
      await expect(page.getByText(text, { exact: true })).toBeVisible()
      for (const viewport of [desktop, mobile]) {
        await page.setViewportSize(viewport)
        await expectFitsViewport(page)
        await expectReadableText(page.getByRole('main'))
      }
    }
  })
