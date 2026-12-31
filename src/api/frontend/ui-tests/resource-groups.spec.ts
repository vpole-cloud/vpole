// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectSelectedSectionVisible,
  mobile,
  useTheme,
} from './support/layout'
import {
  availableComputeProfile,
  defaultIsolationScope,
  observation,
  placement,
  postgresCluster,
  registration,
  resourceGroup,
  runtimeCell,
  serviceWorkspace,
  webService,
} from './support/resources'
import { seaweedFSStorageProfile } from './support/seaweedfs'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const group = resourceGroup('group-shop', {
  name: 'Shop',
  description: 'Everything that the shop needs',
  resourceCount: 3,
})
const checkout = webService('svc-checkout', group, { name: 'checkout' })
const mailer = webService('svc-mailer', group, {
  name: 'notification-mailer-for-the-europe-west-region',
  placement: placement('svc-mailer', group, {
    status: 'Failed',
    failureCode: 'ManifestInvalid',
    observedGeneration: 0,
    failedAttempts: 1,
    retryable: false,
  }),
})
const orders = postgresCluster('pg-orders', group, { name: 'orders' })
const cache = { id: 'redis-cache', name: 'cache' }
const address = `/resource-groups/${group.id}`
const read = `/api/v1${address}`
const scope = defaultIsolationScope(group)
const staging = { ...scope, id: 'scope-staging', name: 'staging', isDefault: false }

const connection = (source: { id: string; name: string }, status: string) => ({
  id: `connection-${source.id}`,
  name: `${source.name}-orders`,
  source: {
    resourceType: 'pole/web-service',
    resourceId: source.id,
    name: source.name,
    resourceGroupId: group.id,
  },
  destination: {
    resourceType: 'pole/postgresql',
    resourceId: orders.id,
    name: orders.name,
    resourceGroupId: group.id,
  },
  status,
  failureCode: status === 'Failed' ? 'NetworkPolicyApplyFailed' : null,
  suspension: null,
})

/** A group with a service that works, one that does not, and the database that both use. */
const shop = (api: FakePoleApi, role: 'Owner' | 'Viewer' = 'Owner') => {
  memberOf(api, { ...alpha, role })
  serviceWorkspace(api, group, [checkout, mailer])
  api.on('GET', `${read}/resources`, (request) => ({
    body: pageOf(request, [
      registration('pole/postgresql', orders, orders.placement),
      registration('pole/web-service', checkout, checkout.placement),
      registration('pole/web-service', mailer, mailer.placement),
    ]),
  }))
  api.on('GET', `${read}/connections`, (request) => ({
    body: pageOf(request, [connection(checkout, 'Applied'), connection(mailer, 'Failed')]),
  }))
  api.json('GET', `${read}/isolation-scopes`, [scope, staging])
  api.json('GET', `${read}/runtime-cells`, [
    runtimeCell(scope),
    runtimeCell(staging, { state: 'failed', failureCode: 'NamespaceOperationFailed' }),
  ])
  api.on('GET', '/api/v1/resource-deployments/observations', (request) => ({
    body: [checkout, orders]
      .filter((item) => request.query.getAll('deploymentId').includes(item.placement.deploymentId))
      .map((item) => observation(item.placement)),
  }))
}
const section = (page: Page, name: string) =>
  page.getByTestId('section-links').getByRole('link', { name })

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

for (const theme of ['light', 'dark'] as const)
  for (const [name, path, text] of [
    ['the list', '/resource-groups', 'Everything that the shop needs'],
    ['the creation page', '/resource-groups/new', 'New resource group'],
    ['Overview', address, 'The last change of notification-mailer'],
    ['Resources', `${address}/resources`, 'PostgreSQL'],
    ['Isolation', `${address}/isolation`, 'The namespace of “staging” is not ready'],
    ['Configuration', `${address}/configuration`, 'Edit resource group'],
    ['Activity', `${address}/activity`, 'created the isolation scope'],
  ] as const)
    test(`${name} of resource groups fits desktop and phone in the ${theme} theme`, async ({
      page,
      api,
    }) => {
      await useTheme(page, theme)
      shop(api)
      await page.goto(path)
      await expect(page.getByRole('main').getByText(text).first()).toBeVisible()
      for (const viewport of [desktop, mobile]) {
        await page.setViewportSize(viewport)
        await expectFitsViewport(page)
        await expectReadableText(page.getByRole('main'))
        if (path.startsWith(address)) await expectSelectedSectionVisible(page)
      }
    })

for (const theme of ['light', 'dark'] as const)
  test(`a group says which resources are deleted, and that their connections wait, in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await useTheme(page, theme)
    shop(api)
    const closing = {
      ...orders.placement,
      status: 'Failed',
      failureCode: 'SeaweedFSAccessClosing',
      failedAttempts: 1,
      retryable: true,
    }
    api.on('GET', `${read}/resources`, (request) => ({
      body: pageOf(request, [
        registration('pole/postgresql', orders, closing, '2099-01-06T10:00:00Z'),
        registration('pole/redis', cache, orders.placement, '2026-01-01T00:00:00Z'),
        registration('pole/web-service', checkout, checkout.placement),
      ]),
    }))
    api.on('GET', `${read}/connections`, (request) => ({
      body: pageOf(request, [connection(checkout, 'Suspended')]),
    }))
    await page.goto(address)
    const main = page.getByRole('main')
    await expect(main.getByRole('link', { name: /^orders/ })).toHaveAccessibleName(/Deleted/)
    await expect(main.getByRole('link', { name: /^cache/ })).toHaveAccessibleName(
      /Deleted, its data is being erased/,
    )
    await expect(main).toContainText('All connections are suspended')
    await expect(main.getByRole('region', { name: 'Needs attention' })).toHaveCount(0)
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      await expectReadableText(main)
    }
    await page.goto(`${address}/resources`)
    await expect(main.getByTestId(`resource-row-${orders.id}`)).toContainText('Deleted')
    await expectFitsViewport(page)
    await expectReadableText(main)

    // After five attempts this is more than a wait.
    api.on('GET', `${read}/resources`, (request) => ({
      body: pageOf(request, [
        registration(
          'pole/seaweedfs',
          orders,
          { ...closing, failedAttempts: 5 },
          '2099-01-06T10:00:00Z',
        ),
      ]),
    }))
    for (const [path, text] of [
      [`${address}/resources`, 'Deleted, not stopped'],
      [address, 'orders is deleted, but its S3 address is still open'],
    ] as const) {
      await page.goto(path)
      await expect(main).toContainText(text)
      for (const viewport of [desktop, mobile]) {
        await page.setViewportSize(viewport)
        await expectFitsViewport(page)
        await expectReadableText(main)
      }
    }
  })

test('a group opens from the list with the keyboard, and its map leads to a resource', async ({
  page,
  api,
}) => {
  shop(api)
  await page.goto('/resource-groups')
  await page.getByRole('main').getByRole('link', { name: 'Shop' }).focus()
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(address)

  // A tile says without its color and its line what the resource does and uses.
  const tile = page.getByRole('main').getByRole('link', { name: /^checkout/ })
  await expect(tile).toHaveAccessibleName(/Web service.*Ready.*Uses orders/)
  await expect(
    page
      .getByRole('main')
      .getByRole('link', { name: /^notification-mailer/ })
      .first(),
  ).toHaveAccessibleName(/Failed.*Uses orders, which it cannot reach/)

  const list = page.getByRole('button', { name: 'List', exact: true })
  await list.focus()
  await page.keyboard.press('Space')
  const connections = page.getByRole('table', { name: 'Connections of this group' })
  // What does not work comes first.
  await expect(connections.getByRole('row').nth(1)).toContainText('Does not work')
  await expect(connections.getByRole('row').nth(2)).toContainText('Open')

  await connections.getByRole('link', { name: 'checkout' }).focus()
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(`/web-services/${checkout.id}`)
  await page.goBack()
  await expect(page).toHaveURL(address)
  await expect(tile).toBeVisible()
})

test('every section of a group has an address that survives Reload and Back', async ({
  page,
  api,
}) => {
  shop(api)
  await page.goto(address)
  for (const [name, path] of [
    ['Resources', 'resources'],
    ['Isolation', 'isolation'],
    ['Configuration', 'configuration'],
    ['Activity', 'activity'],
  ]) {
    await section(page, name).click()
    await expect(page).toHaveURL(`${address}/${path}`)
    await page.reload()
    await expect(section(page, name)).toHaveAttribute('aria-current', 'page')
  }
  await page.goBack()
  await expect(section(page, 'Configuration')).toHaveAttribute('aria-current', 'page')
  await expect(page.getByRole('heading', { name: 'Edit resource group' })).toBeVisible()
})

test('a draft of a group survives another section and asks before it is lost', async ({
  page,
  api,
}) => {
  shop(api)
  await page.goto(`${address}/configuration`)
  await page.getByLabel('Description').fill('A new description')
  await section(page, 'Overview').click()
  await section(page, 'Configuration').click()
  await expect(page.getByLabel('Description')).toHaveValue('A new description')

  await page.getByRole('link', { name: 'Web services', exact: true }).click()
  await expect(page.getByRole('dialog')).toContainText('Discard unsaved changes')
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
  await expect(page).toHaveURL(`${address}/configuration`)
  await expect(page.getByLabel('Description')).toHaveValue('A new description')
})

test('an isolation scope is created and deleted from the keyboard', async ({ page, api }) => {
  shop(api)
  const created = { ...scope, id: 'scope-partners', name: 'partners', isDefault: false }
  let scopes = [scope]
  api.on('GET', `${read}/isolation-scopes`, () => ({ body: scopes }))
  api.on('POST', `${read}/isolation-scopes`, () => {
    scopes = [scope, created]
    return { status: 201, body: created }
  })
  api.on('DELETE', `${read}/isolation-scopes/${created.id}`, () => {
    scopes = [scope]
    return { status: 204 }
  })
  await page.goto(`${address}/isolation`)
  await page.getByRole('button', { name: 'New isolation scope' }).focus()
  await page.keyboard.press('Enter')
  await page.keyboard.type('partners')
  await page.keyboard.press('Enter')

  const table = page.getByRole('table', { name: 'Isolation scopes' })
  await expect(table.getByRole('row', { name: /partners/ })).toContainText('Not used yet')
  expect(api.requestsTo('POST', `${read}/isolation-scopes`)[0].body).toEqual({ name: 'partners' })
  await expect(page.getByRole('button', { name: 'New isolation scope' })).toBeFocused()

  await page.getByRole('button', { name: 'Delete partners' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Delete isolation scope' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(table.getByRole('row', { name: /partners/ })).toHaveCount(0)
})

test('a reader sees the state of a group and no actions', async ({ page, api }) => {
  shop(api, 'Viewer')
  const main = page.getByRole('main')
  await page.goto(address)
  await expect(main.getByRole('link', { name: /^checkout/ })).toBeVisible()
  await expect(main.getByRole('button', { name: 'New resource' })).toHaveCount(0)
  await expect(main.getByRole('button', { name: 'More actions' })).toHaveCount(0)
  await section(page, 'Isolation').click()
  await expect(main.getByText('The namespace of “staging” is not ready')).toBeVisible()
  await expect(main.getByRole('button')).toHaveCount(0)
  await section(page, 'Configuration').click()
  await expect(main.getByText('Your access does not allow changing this.')).toBeVisible()
})

test('the page says what is not known when its reads fail', async ({ page, api }) => {
  shop(api)
  api.problem('GET', `${read}/connections`, 503, { detail: 'Unavailable.' }, 1)
  api.problem('GET', '/api/v1/resource-deployments/observations', 503, { detail: 'Busy.' }, 1)
  await page.goto(address)
  const main = page.getByRole('main')
  await expect(main.getByText('The connections could not be loaded')).toBeVisible()
  await expect(main.getByText('It is not known which resources are ready.')).toBeVisible()
  const tile = main.getByRole('link', { name: /^checkout/ })
  await expect(tile).toHaveAccessibleName(/Deployed/)

  await main
    .getByText('It is not known which resources are ready.')
    .getByRole('button', { name: 'Try again' })
    .click()
  await expect(tile).toHaveAccessibleName(/Ready/)
  await main
    .getByText('The connections could not be loaded')
    .getByRole('button', { name: 'Try again' })
    .click()
  await expect(tile).toHaveAccessibleName(/Uses orders/)
})

/** Two groups, of which the shop is the second, and the choices of every creation form. */
const twoGroups = (api: FakePoleApi) => {
  shop(api)
  const applications = resourceGroup('group-applications', { name: 'Applications' })
  api.on('GET', '/api/v1/resource-groups', (request) => ({
    body: pageOf(request, [applications, group]),
  }))
  api.json('GET', `/api/v1/resource-groups/${applications.id}/isolation-scopes`, [
    defaultIsolationScope(applications),
  ])
  for (const list of ['postgres', 'redis-services', 'seaweedfs'])
    api.on('GET', `/api/v1/${list}`, (request) => ({ body: pageOf(request) }))
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/storage-profiles', [seaweedFSStorageProfile])
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.json('GET', '/api/v1/seaweedfs/capacity', { storageGb: 1, workloadInstances: 4 })
}
const chosenGroup = (page: Page) =>
  page.getByRole('main').getByLabel('Resource group').locator('option:checked')

for (const [type, path] of [
  ['Web service', '/web-services/new'],
  ['PostgreSQL database', '/postgres/new'],
  ['Redis service', '/redis/new'],
  ['SeaweedFS storage', '/seaweedfs/new'],
  ['Secret', '/secrets/new'],
])
  test(`New resource, ${type}, starts with the group that it was opened from`, async ({
    page,
    api,
  }) => {
    twoGroups(api)
    api.problem('GET', '/api/v1/resource-groups/group-unknown/isolation-scopes', 404, {
      detail: 'Resource group not found.',
    })
    const main = page.getByRole('main')
    await page.goto(address)
    await main.getByRole('button', { name: 'New resource' }).click()
    await page.getByRole('menuitem', { name: type }).click()
    await expect(page).toHaveURL(`${path}?group=${group.id}`)
    await expect(chosenGroup(page)).toHaveText('Shop')
    await page.reload()
    await expect(chosenGroup(page)).toHaveText('Shop')

    // Another group never takes the place of one that the reader does not have.
    await page.goto(`${path}?group=group-unknown`)
    await expect(chosenGroup(page)).toHaveText('Selected group is no longer available')
    await expect(
      main.getByText('The selected resource group is no longer available. Select another one.'),
    ).toBeVisible()

    // Without a group in the address the first one is chosen, as before.
    await page.goto(path)
    await expect(chosenGroup(page)).toHaveText('Applications')
  })

test('a creation page opened again without a group forgets the one before', async ({
  page,
  api,
}) => {
  twoGroups(api)
  await page.goto(`/web-services/new?group=${group.id}`)
  await expect(chosenGroup(page)).toHaveText('Shop')
  await page.getByRole('main').getByRole('link', { name: 'Web services' }).click()
  await expect(page).toHaveURL('/web-services')
  await page.getByRole('main').getByRole('link', { name: 'New service' }).click()
  await expect(chosenGroup(page)).toHaveText('Applications')
})
