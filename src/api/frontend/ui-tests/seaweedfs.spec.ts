// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  placement,
  resourceGroup,
  running,
  serviceWorkspace,
  availableStorageProfile,
} from './support/resources'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const group = resourceGroup('group-data', { name: 'customer-data-'.repeat(3) + 'group' })
// Restore is offered only before the stored deadline.
const retainedUntil = '2099-01-01T00:00:00Z'

const instance = (id: string, changes: Record<string, unknown> = {}) => ({
  id,
  name: id,
  resourceGroupId: group.id,
  spec: {
    mode: 'SingleNode',
    storage: { sizeGb: 10, storageProfileId: 'standard' },
    existingPostgresId: null as string | null,
  },
  tags: [] as string[],
  placement: placement(id, group) as ReturnType<typeof placement> | null,
  revision: 1,
  lifecycle: 'Active',
  deletionDeadlineUtc: null as string | null,
  gitOps: null as Record<string, unknown> | null,
  ...changes,
})
type Instance = ReturnType<typeof instance>

const bucket = (owner: Instance, id: string, changes: Record<string, unknown> = {}) => ({
  id,
  seaweedFSId: owner.id,
  name: id,
  secretId: `${id}-secret`,
  revision: 1,
  lifecycle: 'Active',
  deletionDeadlineUtc: null as string | null,
  ...changes,
})
type Bucket = ReturnType<typeof bucket>

const media = instance('media-' + 'objects-'.repeat(2) + 'store', { tags: ['media', 'private'] })
const assets = bucket(media, 'assets-' + 'thumbnails-'.repeat(3) + 'bucket')
const archive = bucket(media, 'archive', {
  revision: 2,
  lifecycle: 'Deleting',
  deletionDeadlineUtc: retainedUntil,
})

const s3Endpoint = {
  id: 's3',
  displayName: 'S3 endpoint',
  protocol: 's3',
  transport: 'TCP',
  port: 8333,
  configuration: [
    {
      key: 'host',
      displayName: 'Host',
      value: 'gateway.' + 'customer-data-group.'.repeat(3) + 'svc',
    },
  ],
}

const profiles = [
  {
    ...availableStorageProfile,
    allowedResourceTypes: [...availableStorageProfile.allowedResourceTypes, 'pole/seaweedfs'],
  },
]

const path = (item: Instance, suffix = '') => `/api/v1/seaweedfs/${item.id}${suffix}`
const workspace = (item: Instance) =>
  `/?view=seaweedfs&resource=${item.id}&tenant=${alpha.id}&section=overview`
const tenantOf = (headers: Record<string, string>) => headers['x-pole-tenant-id']

/** The tenant's SeaweedFS instances and their buckets, healthy unless an instance says otherwise. */
const world = (
  api: FakePoleApi,
  instances: Instance[],
  buckets: Record<string, Bucket[]> = {},
  tenant = alpha,
) => {
  memberOf(api, tenant)
  serviceWorkspace(api, group, [])
  api.json('GET', '/api/v1/storage-profiles', profiles)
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
    { url: string; heading: string; ready?: (page: Page) => Promise<void> }
  > = {
    catalog: { url: '/?view=seaweedfs', heading: 'SeaweedFS instances' },
    create: {
      url: `/?view=seaweedfs&resource=create&tenant=${alpha.id}`,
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
  world(api, [owned], { [owned.id]: [bucket(owned, 'uploads')] })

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
  const target = {
    id: 'target-1',
    displayName: 'Primary cluster',
    workloadConfigurationRevision: 1,
    hasPublicIngress: false,
    publicBaseDomain: null,
    technicalName: 'primary',
    networkPolicy: {
      enforcement: 'Supported',
      readiness: 'EnforcementAttested',
      reason: 'OperatorAttestedSupported',
      lastCheckedAtUtc: null,
      evidenceSource: 'OperatorAttestation',
      overrideEnabled: false,
    },
  }
  api.json('GET', '/api/v1/deployment-targets/available', [target])
  api.json('GET', '/api/v1/compute-profiles/available', [
    {
      id: 'small',
      displayName: 'Small',
      description: '',
      resources: {
        requests: { cpuMillis: 100, memoryMi: 128 },
        limits: { cpuMillis: 200, memoryMi: 256 },
      },
      architecture: 'amd64',
      extendedResources: [],
      isDefault: true,
      revision: 1,
      technicalName: 'small',
    },
  ])
  api.json('GET', '/api/v1/postgres/managed-database-candidates', [
    {
      id: 'pg-shared',
      name: 'shared-ha',
      deploymentTargetId: target.id,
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

  await page.goto(`/?view=seaweedfs&resource=create&tenant=${alpha.id}`)
  await page.getByLabel('Name', { exact: true }).fill('objects')
  await page.getByLabel('Deployment mode').selectOption('Replicated')
  await page.getByLabel('Filer metadata storage').selectOption('existing')
  await page.getByLabel('PostgreSQL cluster').selectOption('pg-shared')
  await expect(page.getByText('workload pods requested')).toContainText('9 workload pods')
  await page.getByRole('button', { name: 'Create SeaweedFS' }).click()

  await expect(
    page.getByRole('main').getByRole('heading', { name: 'objects', exact: true }),
  ).toBeVisible()
  const [candidates] = api.requestsTo('GET', '/api/v1/postgres/managed-database-candidates')
  expect(candidates.query.get('deploymentTargetId')).toBe(target.id)
  const [creation] = api.requestsTo('POST', '/api/v1/seaweedfs')
  expect(tenantOf(creation.headers)).toBe(alpha.id)
  expect(creation.body).toMatchObject({
    name: 'objects',
    resourceGroupId: group.id,
    spec: {
      mode: 'Replicated',
      existingPostgresId: 'pg-shared',
      storage: { sizeGb: 1, storageProfileId: 'standard' },
    },
    computeProfileId: 'small',
    placement: { isolationScopeId: group.defaultIsolationScopeId, deploymentTargetId: target.id },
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
