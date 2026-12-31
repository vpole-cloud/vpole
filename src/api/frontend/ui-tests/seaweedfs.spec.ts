// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { expectReasonInQuestion, refused } from './support/refusals'
import {
  placement,
  postgresCluster,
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
const deletedAt = '2098-12-25T00:00:00Z'

const instance = (id: string, changes: Record<string, unknown> = {}) =>
  seaweedFSInstance(id, group, changes)

const media = instance('media-' + 'objects-'.repeat(2) + 'store', { tags: ['media', 'private'] })
const assets = seaweedFSBucket(media, 'assets-' + 'thumbnails-'.repeat(3) + 'bucket')
const archive = seaweedFSBucket(media, 'archive', {
  revision: 2,
  lifecycle: 'Deleting',
  deletionRequestedAtUtc: deletedAt,
  deletionDeadlineUtc: retainedUntil,
})

const path = (item: SeaweedFSInstance, suffix = '') => `/api/v1/seaweedfs/${item.id}${suffix}`
/** Its change, deletion, restore and erasure. */
const named = (item: SeaweedFSInstance, suffix = '') => `/api/v1/seaweedfs/${item.name}${suffix}`
const workspace = (item: SeaweedFSInstance) => `/seaweedfs/${item.id}`
const bucketPage = (item: SeaweedFSInstance, bucket: SeaweedFSBucket) =>
  `${workspace(item)}/buckets/${bucket.id}`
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

const openDeletion = async (page: Page) => {
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete SeaweedFS' }).click()
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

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
    deletionRequestedAtUtc: deletedAt,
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
      heading: 'New SeaweedFS instance',
    },
    'an instance': {
      url: workspace(media),
      heading: media.name,
      ready: async (page) => {
        await expect(page.getByRole('heading', { name: 'Connect', exact: true })).toBeVisible()
      },
    },
    'the active and the deleted buckets': {
      url: `${workspace(media)}/buckets`,
      heading: media.name,
      ready: async (page) => {
        await expect(page.getByTestId(`bucket-row-${assets.id}`)).toContainText('Active')
        await expect(page.getByTestId(`bucket-row-${archive.id}`)).toContainText('Deleted')
      },
    },
    'an active bucket': {
      url: bucketPage(media, assets),
      heading: assets.name,
      ready: async (page) => {
        await expect(page.getByRole('button', { name: 'Show credentials' })).toBeVisible()
      },
    },
    'a deleted bucket': {
      url: bucketPage(media, archive),
      heading: archive.name,
      ready: async (page) => {
        await expect(page.getByRole('button', { name: 'Restore bucket' })).toBeVisible()
      },
    },
    'the form for a bucket': {
      url: `${workspace(media)}/buckets/new`,
      heading: 'New bucket',
    },
    'the credentials of an instance': {
      url: `${workspace(media)}/credentials`,
      heading: media.name,
      ready: async (page) => {
        await expect(page.getByRole('button', { name: 'Show credentials' })).toBeVisible()
      },
    },
    'the configuration with a change': {
      url: `${workspace(media)}/configuration`,
      heading: media.name,
      open: (page) => page.getByRole('textbox', { name: 'Tags' }).fill('archive, private'),
      ready: async (page) => {
        await expect(page.getByText('1 change')).toBeVisible()
      },
    },
    'a Git-owned replicated instance on existing PostgreSQL': {
      url: workspace(metadata),
      heading: metadata.name,
      ready: async (page) => {
        await expect(page.getByRole('main').getByRole('link', { name: 'shared-ha' })).toBeVisible()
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
      open: openDeletion,
      ready: async (page) => {
        await expect(page.getByText('and 3 connections in groups you cannot see.')).toBeVisible()
      },
    },
    'the question before an erasure': {
      url: workspace(deleting),
      heading: `Erase ${deleting.name} now?`,
      open: (page) => page.getByRole('button', { name: 'Erase now' }).click(),
      ready: async (page) => {
        await expect(page.getByRole('button', { name: 'Erase for good' })).toBeVisible()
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
        api.json(
          'GET',
          '/api/v1/postgres/pg-shared',
          postgresCluster('pg-shared', group, { name: 'shared-ha' }),
        )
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

  await page.goto(`${workspace(media)}/credentials`)
  await page.getByRole('button', { name: 'Show credentials' }).click()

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

  await page.goto(bucketPage(media, assets))
  await expect(page.getByRole('button', { name: 'Delete bucket' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Show credentials' })).toHaveCount(0)
  await expect(
    page.getByTestId('section-links').getByRole('link', { name: 'Credentials' }),
  ).toHaveCount(0)

  memberOf(api, { ...alpha, role: 'Admin' })
  await page.reload()
  await page.getByRole('button', { name: 'Show credentials' }).click()

  await expect(page.getByText('bucket-secret')).toBeVisible()
  expect(api.requestsTo('GET', path(media, '/credentials'))).toEqual([])
})

test('bucket deletion, restore, erasure and key rotation send the revision the console showed', async ({
  page,
  api,
}) => {
  world(api, [media], { [media.id]: [assets, archive] })
  api.json('DELETE', path(media, `/buckets/${assets.id}`), {
    ...assets,
    revision: 2,
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: retainedUntil,
  })
  api.json('POST', path(media, `/buckets/${archive.id}/restore`), {
    ...archive,
    revision: 3,
    lifecycle: 'Active',
    deletionRequestedAtUtc: null,
    deletionDeadlineUtc: null,
  })
  api.json('POST', path(media, `/buckets/${archive.id}/erase`), { ...archive, revision: 3 })
  api.json('POST', path(media, `/buckets/${assets.id}/rotate-credentials`), {
    ...assets,
    revision: 2,
  })
  const dialog = page.getByRole('dialog')

  await page.goto(bucketPage(media, assets))
  await page.getByRole('button', { name: 'Rotate key' }).click()
  await dialog.getByRole('button', { name: 'Rotate key' }).click()
  await expect(dialog).toHaveCount(0)
  await page.getByRole('button', { name: 'Delete bucket' }).click()
  await dialog.getByRole('button', { name: 'Delete bucket' }).click()
  await expect(dialog).toHaveCount(0)
  await page.goto(bucketPage(media, archive))
  // The list keeps the bucket as it was, so the page still offers both.
  await page.getByRole('button', { name: 'Restore bucket' }).click()
  await expect
    .poll(() => api.requestsTo('POST', path(media, `/buckets/${archive.id}/restore`)).length)
    .toBe(1)
  await page.getByRole('button', { name: 'Erase now' }).click()
  await expect(dialog.getByText('Nobody can undo this.')).toBeVisible()
  await expect(dialog.getByText('All its buckets')).toHaveCount(0)
  await dialog.getByRole('button', { name: 'Erase for good' }).click()
  await expect(dialog).toHaveCount(0)

  const [rotation] = api.requestsTo('POST', path(media, `/buckets/${assets.id}/rotate-credentials`))
  expect(rotation.body).toEqual({ expectedRevision: 1 })
  const [deletion] = api.requestsTo('DELETE', path(media, `/buckets/${assets.id}`))
  expect(deletion.query.get('expectedRevision')).toBe('1')
  const [restore] = api.requestsTo('POST', path(media, `/buckets/${archive.id}/restore`))
  expect(restore.body).toEqual({ expectedRevision: 2 })
  const [erasure] = api.requestsTo('POST', path(media, `/buckets/${archive.id}/erase`))
  expect(erasure.body).toEqual({ expectedRevision: 2 })
  for (const request of [rotation, deletion, restore, erasure])
    expect(tenantOf(request.headers)).toBe(alpha.id)
})

test('an instance is changed, deleted, restored and erased by its name, at the version the console showed', async ({
  page,
  api,
}) => {
  const retired = instance('retired-store', {
    revision: 3,
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: retainedUntil,
  })
  world(api, [media, retired])
  for (const [method, item, suffix] of [
    ['PUT', media, ''],
    ['DELETE', media, ''],
    ['POST', retired, '/restore'],
    ['POST', retired, '/erase'],
  ] as const)
    api.on(method, named(item, suffix), () => ({
      status: 202,
      body: {
        id: item.id,
        placement: item.placement,
        ...(suffix === '/restore' && { lostConnections: { visible: [], hiddenCount: 0 } }),
      },
    }))

  await page.goto(`${workspace(media)}/configuration`)
  await page.getByRole('textbox', { name: 'Tags' }).fill('archive, private')
  await page.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(page.getByRole('button', { name: 'Discard' })).toHaveCount(0)
  const dialog = page.getByRole('dialog')
  await openDeletion(page)
  await expect(dialog.getByText('A restore opens them again.')).toBeVisible()
  await dialog.getByRole('button', { name: 'Delete SeaweedFS' }).click()
  await expect(dialog).toHaveCount(0)
  await page.goto(workspace(retired))
  await expect(page.getByText('opens its connections again')).toBeVisible()
  await page.getByRole('button', { name: 'Restore instance' }).click()
  await expect.poll(() => api.requestsTo('POST', named(retired, '/restore')).length).toBe(1)
  await page.getByRole('button', { name: 'Erase now' }).click()
  await expect(dialog.getByText('All its buckets are erased with it')).toBeVisible()
  await dialog.getByRole('button', { name: 'Erase for good' }).click()
  await expect(dialog).toHaveCount(0)

  const [change] = api.requestsTo('PUT', named(media))
  expect(change.body).toEqual({ tags: ['archive', 'private'] })
  expect(change.headers['if-match']).toBe(`"${media.id}.${media.revision}"`)
  const [restore] = api.requestsTo('POST', named(retired, '/restore'))
  expect(restore.headers['if-match']).toBe(`"${retired.id}.3"`)
  const [erasure] = api.requestsTo('POST', named(retired, '/erase'))
  expect(erasure.headers['if-match']).toBe(`"${retired.id}.3"`)
  const [deletion] = api.requestsTo('DELETE', named(media))
  expect(deletion.query.get('confirmedConnections')).toBe('reviewed')
  expect(deletion.headers['if-match']).toBe(`"${media.id}.${media.revision}"`)
  for (const request of [change, deletion, restore, erasure])
    expect(tenantOf(request.headers)).toBe(alpha.id)
})

test('a restore names the connections that did not come back', async ({ page, api }) => {
  const retired = instance('retired-store', {
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: retainedUntil,
  })
  world(api, [retired])
  const end = (resourceType: string, resourceId: string, name: string) => ({
    resourceType,
    resourceId,
    name,
  })
  api.on('POST', named(retired, '/restore'), () => {
    world(api, [instance('retired-store')])
    return {
      status: 202,
      body: {
        id: retired.id,
        placement: retired.placement,
        lostConnections: {
          visible: [
            {
              id: 'connection-uploads',
              name: 'uploads',
              source: end('pole/web-service', 'svc-shop', 'shop'),
              destination: end('pole/seaweedfs', retired.id, retired.name),
            },
          ],
          hiddenCount: 2,
        },
      },
    }
  })
  await page.goto(workspace(retired))
  await page.getByRole('button', { name: 'Restore instance' }).click()
  const main = page.getByRole('main')
  await expect(main).toContainText('It is restored without these connections')
  await expect(main).toContainText('uploads · shop → retired-store')
  await expect(main).toContainText('and 2 connections in groups you cannot see.')
  await expectFitsViewport(page)
  await page.getByRole('button', { name: 'Hide' }).click()
  await expect(main).not.toContainText('It is restored without')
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

  await page.goto(`${workspace(owned)}/buckets`)
  await expect(page.getByRole('link', { name: 'New bucket' })).toBeVisible()
  await page.getByRole('link', { name: 'uploads' }).click()
  await expect(page.getByRole('button', { name: 'Rotate key' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'More actions' })).toHaveCount(0)
  await page.getByTestId('section-links').getByRole('link', { name: 'Configuration' }).click()
  await expect(page.getByRole('heading', { name: 'Tags' })).toBeVisible()
  await expect(page.getByRole('textbox', { name: 'Tags' })).toHaveCount(0)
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
  running(api, 'pole/seaweedfs', created, group.id, [created.placement!])

  await page.goto(`/seaweedfs/new`)
  await expect(
    page.locator('label.field', { has: page.locator('.field__required') }).locator('.field__label'),
  ).toHaveText(['Name', 'Resource group', 'Disk for files (GiB)'])
  await page.getByLabel('Name', { exact: true }).fill('objects')
  await page.getByRole('radio', { name: 'Replicated' }).check()
  await page.getByText('More settings', { exact: true }).click()
  await page.getByLabel('Metadata of the files').selectOption('existing')
  await page.getByLabel('PostgreSQL cluster').selectOption('pg-shared')
  await expect(page.getByRole('region', { name: 'What will be created' })).toContainText('9 pods')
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

  await expect(page.getByRole('heading', { name: 'Connect', exact: true })).toBeVisible()
  await expect(page.getByText('Configuration is pending.')).toHaveCount(0)
})

const retired = instance('retired', {
  revision: 3,
  lifecycle: 'Deleting',
  deletionRequestedAtUtc: deletedAt,
  deletionDeadlineUtc: retainedUntil,
})
for (const [action, item, url, method, address, button, confirm = button] of [
  [
    'key rotation',
    media,
    bucketPage(media, assets),
    'POST',
    path(media, `/buckets/${assets.id}/rotate-credentials`),
    'Rotate key',
  ],
  [
    'bucket deletion',
    media,
    bucketPage(media, assets),
    'DELETE',
    path(media, `/buckets/${assets.id}`),
    'Delete bucket',
  ],
  [
    'bucket erasure',
    media,
    bucketPage(media, archive),
    'POST',
    path(media, `/buckets/${archive.id}/erase`),
    'Erase now',
    'Erase for good',
  ],
  [
    'instance erasure',
    retired,
    workspace(retired),
    'POST',
    named(retired, '/erase'),
    'Erase now',
    'Erase for good',
  ],
] as const)
  test(`a refused ${action} is explained in the question`, async ({ page, api }) => {
    world(api, [item], { [media.id]: [assets, archive] })
    api.on(method, address, refused('Another change of the store still runs.'))
    await page.goto(url)
    await expectReasonInQuestion(page, {
      open: () => page.getByRole('button', { name: button }).click(),
      confirm,
      reason: 'Another change of the store still runs.',
    })
  })

test('a refused restore is explained on the page', async ({ page, api }) => {
  world(api, [retired])
  api.on('POST', named(retired, '/restore'), refused('Another change of the store still runs.'))
  await page.goto(workspace(retired))
  await page.getByRole('button', { name: 'Restore instance' }).click()
  await expect(
    page.getByRole('main').getByText('Another change of the store still runs.'),
  ).toBeVisible()
  await expect(page.getByRole('button', { name: 'Restore instance' })).toBeEnabled()
})

test('a question does not repeat why an earlier action was refused', async ({ page, api }) => {
  world(api, [media], { [media.id]: [assets] })
  const answer = refused('Another change of the store still runs.')
  api.on('POST', path(media, `/buckets/${assets.id}/rotate-credentials`), answer)
  await page.goto(bucketPage(media, assets))
  await page.getByRole('button', { name: 'Rotate key' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByRole('button', { name: 'Rotate key' }).click()
  await expect(dialog.getByRole('alert')).toBeVisible()
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(page.getByRole('main').getByRole('alert')).toHaveCount(0)
  await page.getByRole('button', { name: 'Delete bucket' }).click()
  await expect(dialog).toBeVisible()
  await expect(dialog.getByRole('alert')).toHaveCount(0)
})

test('a bucket that somebody else changed is loaded again before the next attempt', async ({
  page,
  api,
}) => {
  world(api, [media], { [media.id]: [assets] })
  const address = path(media, `/buckets/${assets.id}/rotate-credentials`)
  api.on('POST', address, () => {
    // The new name shows when the page has the new version.
    api.json('GET', path(media, '/buckets'), [
      { ...assets, name: 'renamed', revision: assets.revision + 1 },
    ])
    return {
      status: 409,
      body: { title: 'Changed', status: 409, code: 'seaweedfs.revision-conflict' },
    }
  })
  await page.goto(bucketPage(media, assets))
  const rotate = async () => {
    await page.getByRole('button', { name: 'Rotate key' }).click()
    await page.getByRole('dialog').getByRole('button', { name: 'Rotate key' }).click()
  }
  await rotate()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(page.getByText('The bucket changed after this page loaded it')).toBeVisible()
  await expect(page.getByRole('heading', { name: 'renamed', exact: true })).toBeVisible()
  await rotate()
  await expect.poll(() => api.requestsTo('POST', address).length).toBe(2)
  expect(api.requestsTo('POST', address).map((request) => request.body)).toEqual([
    { expectedRevision: assets.revision },
    { expectedRevision: assets.revision + 1 },
  ])
})

test('an instance and a bucket keep their place over Reload and Back', async ({ page, api }) => {
  world(api, [media], { [media.id]: [assets, archive] })
  await page.goto(workspace(media))
  await page.getByTestId('section-links').getByRole('link', { name: 'Buckets' }).click()
  await page.getByRole('link', { name: assets.name }).click()
  await expect(page).toHaveURL(new RegExp(`${bucketPage(media, assets)}$`))
  await page.reload()
  await expect(page.getByRole('heading', { name: assets.name, exact: true })).toBeVisible()
  await page.goBack()
  await expect(page.getByTestId(`bucket-row-${archive.id}`)).toBeVisible()
  await page.goBack()
  await expect(page.getByRole('heading', { name: 'Connect', exact: true })).toBeVisible()
})

test('the parts of a bucket page do not touch each other', async ({ page, api }) => {
  world(api, [media], { [media.id]: [assets] })
  api.json('GET', path(media, `/buckets/${assets.id}/credentials`), {
    accessKey: 'bucket-access',
    secretKey: 'bucket-secret',
  })
  await page.goto(bucketPage(media, assets))
  await page.getByRole('button', { name: 'Show credentials' }).click()
  await expect(page.getByText('bucket-secret')).toBeVisible()
  const bucket = page.getByRole('article', { name: `Bucket ${assets.name}` })
  for (const viewport of [desktop, mobile]) {
    await page.setViewportSize(viewport)
    const boxes = await Promise.all(
      [
        page.getByTestId('section-links'),
        bucket.getByRole('button', { name: 'Delete bucket' }),
        bucket.getByRole('button', { name: 'Hide credentials' }),
        bucket.getByText('S3 address', { exact: true }),
      ].map(async (part) => (await part.boundingBox())!),
    )
    for (const [index, box] of boxes.slice(1).entries())
      expect(
        box.y - boxes[index].y - boxes[index].height,
        `above part ${index + 1} at ${viewport.width} px`,
      ).toBeGreaterThan(8)
  }
})
