// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { expectReasonInQuestion, refused } from './support/refusals'
import {
  placement,
  resourceGroup,
  running,
  serviceWorkspace,
  availableComputeProfile,
} from './support/resources'
import {
  s3Endpoint,
  seaweedFSBucket,
  seaweedFSInstance,
  seaweedFSStorageProfile,
  type SeaweedFSBucket,
  type SeaweedFSInstance,
} from './support/seaweedfs'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const group = resourceGroup('group-data', { name: 'customer-data-'.repeat(3) + 'group' })
// Restore is offered only before the stored deadline.
const retainedUntil = '2099-01-01T00:00:00Z'

const instance = (id: string, changes: Record<string, unknown> = {}) =>
  seaweedFSInstance(id, group, changes)

const media = instance('media-' + 'objects-'.repeat(2) + 'store', { tags: ['media', 'private'] })
const assets = seaweedFSBucket(media, 'assets-' + 'thumbnails-'.repeat(3) + 'bucket')
const archive = seaweedFSBucket(media, 'archive', {
  revision: 2,
  lifecycle: 'Deleting',
  deletionDeadlineUtc: retainedUntil,
})

const path = (item: SeaweedFSInstance, suffix = '') => `/api/v1/seaweedfs/${item.id}${suffix}`
/** Its change, deletion and restore. */
const named = (item: SeaweedFSInstance, suffix = '') => `/api/v1/seaweedfs/${item.name}${suffix}`
const workspace = (item: SeaweedFSInstance) => `/seaweedfs/${item.id}`
const tenantOf = (headers: Record<string, string>) => headers['x-pole-tenant-id']

/** The tenant's SeaweedFS instances and their buckets, healthy unless an instance says otherwise. */
const world = (
  api: FakePoleApi,
  instances: SeaweedFSInstance[],
  buckets: Record<string, SeaweedFSBucket[]> = {},
  tenant = alpha,
) => {
  memberOf(api, tenant)
  serviceWorkspace(api, group, [])
  api.json('GET', '/api/v1/storage-profiles', [seaweedFSStorageProfile])
  api.on('GET', '/api/v1/seaweedfs', (request) => ({ body: pageOf(request, instances) }))
  api.on('GET', '/api/v1/seaweedfs/capacity', (request) => ({
    body: {
      storageGb: Number(request.query.get('sizeGb')) * 3,
      workloadInstances: request.query.get('usesExistingPostgres') === 'true' ? 9 : 12,
    },
  }))
  for (const item of instances) {
    api.json('GET', path(item), item)
    api.json('GET', path(item, '/buckets'), buckets[item.id] ?? [])
    api.json('GET', named(item, '/deletion'), {
      confirmation: 'reviewed',
      visible: Array.from({ length: 12 }, (_, index) => ({
        id: `connection-${index}`,
        name: `objects-of-${'the-storefront-'.repeat(3)}${index}`,
        source: { resourceType: 'pole/web-service', resourceId: 'web', name: 'storefront' },
        destination: { resourceType: 'pole/seaweedfs', resourceId: item.id, name: item.name },
      })),
      hiddenCount: 3,
    })
    running(api, 'pole/seaweedfs', item, group.id, item.placement ? [item.placement] : [], [
      s3Endpoint,
    ])
  }
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

// An instance has a single overview section, so its workspace shows no section tabs to check.
test.describe('every SeaweedFS screen fits desktop and phone', () => {
  const metadata = instance('replicated-' + 'metadata-'.repeat(2) + 'store', {
    spec: {
      mode: 'Replicated',
      storage: { sizeGb: 100, storageProfileId: 'standard' },
      existingPostgresId: 'pg-shared',
    },
    gitOps: {
      sourceId: 'source-1',
      sourceUrl: 'https://github.com/acme/platform',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  const prepared = instance('prepared-store', {
    lifecycle: 'Prepared',
    placement: placement('prepared-store', group, { status: 'Pending', observedGeneration: 0 }),
  })
  const deleting = instance('retired-store', {
    revision: 3,
    lifecycle: 'Deleting',
    deletionDeadlineUtc: retainedUntil,
  })

  const screens: Record<
    string,
    {
      url: string
      heading: string
      open?: (page: Page) => Promise<void>
      ready?: (page: Page) => Promise<void>
    }
  > = {
    catalog: { url: '/seaweedfs', heading: 'SeaweedFS instances' },
    create: {
      url: `/seaweedfs/new`,
      heading: 'Create SeaweedFS instance',
    },
    'an instance with active and retained buckets': {
      url: workspace(media),
      heading: media.name,
      ready: async (page) => {
        await expect(page.getByRole('heading', { name: archive.name })).toBeVisible()
        await expect(page.getByRole('button', { name: 'Restore bucket' })).toBeVisible()
      },
    },
    'a Git-owned replicated instance on existing PostgreSQL': {
      url: workspace(metadata),
      heading: metadata.name,
      ready: async (page) => {
        await expect(
          page.getByRole('button', { name: 'existing PostgreSQL cluster' }),
        ).toBeVisible()
      },
    },
    'an instance that is still being created': {
      url: workspace(prepared),
      heading: prepared.name,
      ready: async (page) => {
        await expect(page.getByText('Configuration is pending.')).toBeVisible()
      },
    },
    'the deletion of a connected instance': {
      url: workspace(media),
      heading: `Delete ${media.name}?`,
      open: (page) => page.getByRole('button', { name: 'Delete instance' }).click(),
      ready: async (page) => {
        await expect(page.getByText('and 3 connections in groups you cannot see.')).toBeVisible()
      },
    },
    'an instance retained after deletion': {
      url: workspace(deleting),
      heading: deleting.name,
      ready: async (page) => {
        await expect(page.getByRole('button', { name: 'Restore instance' })).toBeVisible()
      },
    },
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, screen] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        world(api, [media, metadata, prepared, deleting], { [media.id]: [assets, archive] })

        await page.goto(screen.url)
        await screen.open?.(page)
        await expect(
          page
            .getByRole('main')
            .getByRole('heading', { name: screen.heading, exact: true })
            .first(),
        ).toBeVisible()
        await screen.ready?.(page)

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
        }
      })
})

test('an owner reveals the administrator credentials for the active tenant', async ({
  page,
  api,
}) => {
  world(api, [media], { [media.id]: [assets] })
  api.json('GET', path(media, '/credentials'), {
    accessKey: 'admin-access',
    secretKey: 'admin-secret',
  })

  await page.goto(workspace(media))
  await page.getByRole('button', { name: 'Show administrator credentials' }).click()

  await expect(page.getByText('admin-secret')).toBeVisible()
  const [request] = api.requestsTo('GET', path(media, '/credentials'))
  expect(tenantOf(request.headers)).toBe(alpha.id)

  await page.getByRole('button', { name: 'Hide credentials' }).click()
  await expect(page.getByText('admin-secret')).toHaveCount(0)
})

test('credential reveal follows the credentials permission, which a member lacks', async ({
  page,
  api,
}) => {
  world(api, [media], { [media.id]: [assets] }, { ...alpha, role: 'Member' })
  api.json('GET', path(media, `/buckets/${assets.id}/credentials`), {
    accessKey: 'bucket-access',
    secretKey: 'bucket-secret',
  })

  await page.goto(workspace(media))
  await expect(page.getByRole('button', { name: 'Delete bucket' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Show bucket credentials' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Show administrator credentials' })).toHaveCount(0)

  memberOf(api, { ...alpha, role: 'Admin' })
  await page.reload()
  await page.getByRole('button', { name: 'Show bucket credentials' }).click()

  await expect(page.getByText('bucket-secret')).toBeVisible()
  expect(api.requestsTo('GET', path(media, '/credentials'))).toEqual([])
})

test('bucket deletion, restore and key rotation send the revision the console showed', async ({
  page,
  api,
}) => {
  world(api, [media], { [media.id]: [assets, archive] })
  api.json('DELETE', path(media, `/buckets/${assets.id}`), {
    ...assets,
    revision: 2,
    lifecycle: 'Deleting',
    deletionDeadlineUtc: retainedUntil,
  })
  api.json('POST', path(media, `/buckets/${archive.id}/restore`), {
    ...archive,
    revision: 3,
    lifecycle: 'Active',
    deletionDeadlineUtc: null,
  })
  api.json('POST', path(media, `/buckets/${assets.id}/rotate-credentials`), {
    ...assets,
    revision: 2,
  })
  const dialog = page.getByRole('dialog')

  await page.goto(workspace(media))
  await page.getByRole('button', { name: 'Rotate key' }).click()
  await dialog.getByRole('button', { name: 'Rotate key' }).click()
  await expect(dialog).toHaveCount(0)
  await page.getByRole('button', { name: 'Delete bucket' }).click()
  await dialog.getByRole('button', { name: 'Delete' }).click()
  await expect(dialog).toHaveCount(0)
  await page.getByRole('button', { name: 'Restore bucket' }).click()
  await dialog.getByRole('button', { name: 'Restore' }).click()
  await expect(dialog).toHaveCount(0)

  const [rotation] = api.requestsTo('POST', path(media, `/buckets/${assets.id}/rotate-credentials`))
  expect(rotation.body).toEqual({ expectedRevision: 1 })
  const [deletion] = api.requestsTo('DELETE', path(media, `/buckets/${assets.id}`))
  expect(deletion.query.get('expectedRevision')).toBe('1')
  const [restore] = api.requestsTo('POST', path(media, `/buckets/${archive.id}/restore`))
  expect(restore.body).toEqual({ expectedRevision: 2 })
  for (const request of [rotation, deletion, restore])
    expect(tenantOf(request.headers)).toBe(alpha.id)
})

test('an instance is changed, deleted and restored by its name, at the version the console showed', async ({
  page,
  api,
}) => {
  const retired = instance('retired-store', {
    revision: 3,
    lifecycle: 'Deleting',
    deletionDeadlineUtc: retainedUntil,
  })
  world(api, [media, retired])
  for (const [method, item, suffix] of [
    ['PUT', media, ''],
    ['DELETE', media, ''],
    ['POST', retired, '/restore'],
  ] as const)
    api.on(method, named(item, suffix), () => ({
      status: 202,
      body: { id: item.id, placement: item.placement },
    }))

  await page.goto(workspace(media))
  await page.getByLabel('Tags').fill('archive, private')
  await page.getByRole('button', { name: 'Save tags' }).click()
  await expect(page.getByRole('button', { name: 'Discard tag changes' })).toHaveCount(0)
  const dialog = page.getByRole('dialog')
  await page.getByRole('button', { name: 'Delete instance' }).click()
  await expect(dialog.getByText('A restore does not bring connections back.')).toBeVisible()
  await dialog.getByRole('button', { name: 'Delete' }).click()
  await expect(dialog).toHaveCount(0)
  await page.goto(workspace(retired))
  await page.getByRole('button', { name: 'Restore instance' }).click()
  await expect(dialog.getByText('Its connections do not come back')).toBeVisible()
  await dialog.getByRole('button', { name: 'Restore' }).click()
  await expect(dialog).toHaveCount(0)

  const [change] = api.requestsTo('PUT', named(media))
  expect(change.body).toEqual({ tags: ['archive', 'private'] })
  expect(change.headers['if-match']).toBe(`"${media.id}.${media.revision}"`)
  const [restore] = api.requestsTo('POST', named(retired, '/restore'))
  expect(restore.headers['if-match']).toBe(`"${retired.id}.3"`)
  const [deletion] = api.requestsTo('DELETE', named(media))
  expect(deletion.query.get('confirmedConnections')).toBe('reviewed')
  expect(deletion.headers['if-match']).toBe(`"${media.id}.${media.revision}"`)
  for (const request of [change, deletion, restore])
    expect(tenantOf(request.headers)).toBe(alpha.id)
})

test('a Git-owned instance keeps bucket operations but not its desired configuration', async ({
  page,
  api,
}) => {
  const owned = instance('git-owned-store', {
    gitOps: {
      sourceId: 'source-1',
      sourceUrl: 'https://github.com/acme/platform',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  world(api, [owned], { [owned.id]: [seaweedFSBucket(owned, 'uploads')] })

  await page.goto(workspace(owned))

  await expect(page.getByRole('button', { name: 'Create bucket' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Rotate key' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Delete instance' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Save tags' })).toHaveCount(0)
})

test('a replicated instance can keep its filer metadata on an existing PostgreSQL cluster', async ({
  page,
  api,
}) => {
  world(api, [])
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/postgres/managed-database-candidates', [
    {
      id: 'pg-shared',
      name: 'shared-ha',
      resourceGroupId: group.id,
      isolationScopeId: group.defaultIsolationScopeId,
      instances: 3,
      replicationMode: 'SynchronousHa',
    },
  ])
  api.json(
    'POST',
    '/api/v1/seaweedfs',
    {
      seaweedFSId: 'objects',
      placement: placement('objects', group, { status: 'Pending', observedGeneration: 0 }),
    },
    202,
  )
  const created = instance('objects', { lifecycle: 'Prepared' })
  api.json('GET', path(created), created)
  api.json('GET', path(created, '/buckets'), [])
  running(api, 'pole/seaweedfs', created, group.id, [])

  await page.goto(`/seaweedfs/new`)
  await expect(
    page.locator('label.field', { has: page.locator('.field__required') }).locator('.field__label'),
  ).toHaveText([
    'Name',
    'Resource group',
    'Isolation scope',
    'Data disk per volume server (GiB)',
    'Storage profile',
    'Compute profile',
  ])
  await page.getByLabel('Name', { exact: true }).fill('objects')
  await page.getByLabel('Deployment mode').selectOption('Replicated')
  await page.getByLabel('Filer metadata storage').selectOption('existing')
  await page.getByLabel('PostgreSQL cluster').selectOption('pg-shared')
  await expect(page.getByText('workload pods requested')).toContainText('9 workload pods')
  await page.getByRole('button', { name: 'Create SeaweedFS' }).click()

  await expect(
    page.getByRole('main').getByRole('heading', { name: 'objects', exact: true }),
  ).toBeVisible()
  const [creation] = api.requestsTo('POST', '/api/v1/seaweedfs')
  expect(tenantOf(creation.headers)).toBe(alpha.id)
  expect(creation.body).toEqual({
    name: 'objects',
    resourceGroup: group.name,
    mode: 'Replicated',
    storage: { sizeGb: 1, profile: seaweedFSStorageProfile.technicalName },
    tags: [],
    placement: {
      isolationScope: 'default',
      computeProfile: availableComputeProfile.technicalName,
    },
    metadata: { postgresCluster: 'shared-ha' },
  })
})

test('a realtime change refreshes the open instance once provisioning finishes', async ({
  page,
  api,
  realtime,
}) => {
  await realtime.enable()
  let current = instance('objects', { lifecycle: 'Prepared' })
  world(api, [current])
  api.on('GET', path(current), () => ({ body: current }))

  await page.goto(workspace(current))
  await expect(page.getByText('Configuration is pending.')).toBeVisible()
  await expect
    .poll(() => realtime.subscriptions())
    .toContainEqual({ topic: 'seaweedfs', tenantId: alpha.id, resourceId: current.id })

  current = { ...current, lifecycle: 'Active', revision: 2 }
  await realtime.change({ topic: 'seaweedfs', tenantId: alpha.id, resourceId: current.id })

  await expect(page.getByRole('button', { name: 'Create bucket' })).toBeVisible()
  await expect(page.getByText('Configuration is pending.')).toHaveCount(0)
})

const retired = instance('retired', {
  revision: 3,
  lifecycle: 'Deleting',
  deletionDeadlineUtc: retainedUntil,
})
for (const [action, item, method, address, button, confirm] of [
  [
    'key rotation',
    media,
    'POST',
    path(media, `/buckets/${assets.id}/rotate-credentials`),
    'Rotate key',
    'Rotate key',
  ],
  [
    'bucket deletion',
    media,
    'DELETE',
    path(media, `/buckets/${assets.id}`),
    'Delete bucket',
    'Delete',
  ],
  [
    'bucket restore',
    media,
    'POST',
    path(media, `/buckets/${archive.id}/restore`),
    'Restore bucket',
    'Restore',
  ],
  ['instance restore', retired, 'POST', named(retired, '/restore'), 'Restore instance', 'Restore'],
] as const)
  test(`a refused ${action} is explained in the question`, async ({ page, api }) => {
    world(api, [item], { [media.id]: [assets, archive] })
    api.on(method, address, refused('Another change of the store still runs.'))
    await page.goto(workspace(item))
    await expectReasonInQuestion(page, {
      open: () => page.getByRole('button', { name: button }).click(),
      confirm,
      reason: 'Another change of the store still runs.',
    })
  })

test('a question does not repeat why an earlier action was refused', async ({ page, api }) => {
  world(api, [media], { [media.id]: [assets] })
  api.on('POST', path(media, '/buckets'), refused('This bucket name is taken.'))
  await page.goto(workspace(media))
  await page.getByLabel('Bucket name').fill('another')
  await page.getByRole('button', { name: 'Create bucket' }).click()
  const failure = page.getByText('The request failed. Refresh the instance before retrying.')
  await expect(failure).toBeVisible()
  await page.getByRole('button', { name: 'Rotate key' }).click()
  await expect(page.getByRole('dialog')).toBeVisible()
  await expect(page.getByRole('dialog').getByRole('alert')).toHaveCount(0)
  await expect(failure).toHaveCount(0)
})

test('a bucket that somebody else changed is loaded again before the next attempt', async ({
  page,
  api,
}) => {
  world(api, [media], { [media.id]: [assets] })
  const address = path(media, `/buckets/${assets.id}/rotate-credentials`)
  api.on('POST', address, () => {
    api.json('GET', path(media, '/buckets'), [
      { ...assets, revision: assets.revision + 1 },
      archive,
    ])
    return {
      status: 409,
      body: { title: 'Changed', status: 409, code: 'seaweedfs.revision-conflict' },
    }
  })
  await page.goto(workspace(media))
  const rotate = async () => {
    await page.getByRole('button', { name: 'Rotate key' }).click()
    await page.getByRole('dialog').getByRole('button', { name: 'Rotate key' }).click()
  }
  await rotate()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(page.getByText('The bucket changed after this page loaded it')).toBeVisible()
  // The next attempt sends the revision that the page has. The other bucket shows that it has the new one.
  await expect(page.getByRole('heading', { name: archive.name, exact: true })).toBeVisible()
  await rotate()
  await expect.poll(() => api.requestsTo('POST', address).length).toBe(2)
  expect(api.requestsTo('POST', address).map((request) => request.body)).toEqual([
    { expectedRevision: assets.revision },
    { expectedRevision: assets.revision + 1 },
  ])
})

test('the parts of an instance do not touch each other', async ({ page, api }) => {
  world(api, [media], { [media.id]: [assets] })
  await page.goto(workspace(media))
  const main = page.getByRole('main')
  await expect(main.getByRole('heading', { name: media.name, exact: true }).first()).toBeVisible()
  const boxes = await Promise.all(
    [
      page.getByTestId('workspace-tabs'),
      main.locator('.ui-page-header').filter({ visible: true }),
      page.getByTestId('section-tabs').filter({ visible: true }),
      main.getByRole('tabpanel', { name: 'Overview' }).locator('.panel').first(),
      main.getByRole('tabpanel', { name: 'Overview' }).locator('.panel').nth(1),
    ].map(async (part) => (await part.boundingBox())!),
  )
  for (const [index, box] of boxes.slice(1).entries())
    expect(box.y - boxes[index].y - boxes[index].height, `above part ${index + 1}`).toBeGreaterThan(
      12,
    )
})
