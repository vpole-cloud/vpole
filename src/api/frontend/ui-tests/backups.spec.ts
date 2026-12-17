// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { ada, alpha, beta, memberOf, noResourceGroups } from './support/world'

const root = '/api/v1/backups'
const view = '/?view=backups'
const at = '2026-11-01T09:00:00Z'

const destination = (id: string, changes = {}) => ({
  id,
  name: id,
  resourceGroupId: 'group-apps',
  isolationScopeId: 'group-apps-default',
  endpoint: 'https://s3.example.com',
  bucket: 'pole-backups',
  prefix: 'tenant-a',
  credentialSecretId: 'secret-s3',
  accessKeyIdKey: 'accessKeyId',
  secretAccessKeyKey: 'secretAccessKey',
  revision: 3,
  gitOps: null,
  ...changes,
})

const policy = (id: string, changes = {}) => ({
  id,
  name: id,
  resourceGroupId: 'group-orders',
  resourceType: 'pole/postgres',
  resourceId: 'pg-orders',
  destinationId: 'dest-s3',
  schedule: '0 3 * * *',
  suspended: false,
  retentionDays: 14,
  revision: 1,
  appliedRevision: 1,
  archiveId: 'archive-orders',
  failureCode: null,
  deleting: false,
  nextScheduledAt: null,
  lastSuccessfulBackupAt: null,
  walArchivingStatus: null,
  gitOps: null,
  ...changes,
})

const operation = (id: string, changes = {}) => ({
  id,
  resourceGroupId: 'group-orders',
  policyId: 'nightly',
  archiveId: 'archive-orders',
  kind: 'Backup',
  state: 'Running',
  createdAt: at,
  updatedAt: at,
  failureCode: null,
  newResourceId: null,
  backupId: null,
  targetTime: null,
  ...changes,
})

const s3 = destination('dest-s3', { name: 'Offsite S3' })
const nightly = policy('nightly', { name: 'Nightly orders', suspended: true })

const inventory = (
  api: FakePoleApi,
  { destinations = [s3], policies = [nightly], operations = [operation('op-1')] } = {},
) => {
  api.json('GET', `${root}/destinations`, destinations)
  api.json('GET', `${root}/policies`, policies)
  api.json('GET', `${root}/archives`, [])
  api.json('GET', `${root}/operations`, { items: operations, nextCursor: null })
}

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  noResourceGroups(api)
})

test('an owner sees destinations, policies and operations with their state', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  inventory(api)

  await page.goto(view)

  await expect(page.getByTestId(`backup-destination-${s3.id}`)).toContainText(
    'https://s3.example.com · pole-backups/tenant-a',
  )
  await expect(page.getByTestId(`backup-policy-${nightly.id}`)).toContainText('0 3 * * * · Paused')
  await expect(page.getByTestId('backup-operation-op-1')).toContainText('Running')
  for (const action of ['Connect storage', 'Add policy'])
    await expect(page.getByRole('button', { name: action })).toBeVisible()
})

test('a viewer cannot change backups', async ({ page, api }) => {
  memberOf(api, { ...beta, isDefault: true })
  inventory(api)

  await page.goto(view)

  await expect(page.getByTestId(`backup-destination-${s3.id}`)).toBeVisible()
  for (const action of ['Connect storage', 'Add policy', 'Disconnect'])
    await expect(page.getByRole('button', { name: action })).toHaveCount(0)
})

test('a platform administrator who is a viewer cannot restore or forget archives', async ({
  page,
  api,
  signIn,
}) => {
  await signIn({ ...ada, roles: ['pole-platform-admin'] })
  memberOf(api, { ...beta, isDefault: true })
  inventory(api)
  api.json('GET', `${root}/archives`, [
    {
      id: 'archive-retired',
      resourceGroupId: 'group-orders',
      resourceType: 'pole/postgres',
      resourceId: 'pg-orders',
      resourceName: 'orders',
      destinationId: s3.id,
      serverName: 'orders-1',
      active: false,
      createdAt: at,
      supportsPointInTimeRecovery: true,
      storageGiB: 10,
    },
  ])
  api.json('GET', `${root}/archives/archive-retired/backups`, [
    { backupId: 'backup-1', completedAt: at },
  ])

  await page.goto(view)
  await page.getByLabel('Source archive').selectOption('archive-retired')

  await expect(page.getByRole('button', { name: 'Refresh backup list' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Forget retired archive' })).toHaveCount(0)
  await expect(page.getByLabel('New cluster name')).toHaveCount(0)
})

test('one failed list is reported while the others remain usable', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api)
  api.problem('GET', `${root}/policies`, 503, { detail: 'Policy store is unavailable.' })

  await page.goto(view)

  await expect(page.getByRole('main').getByText('Policy store is unavailable.')).toBeVisible()
  await expect(page.getByTestId(`backup-destination-${s3.id}`)).toBeVisible()
  await expect(page.getByTestId('backup-operation-op-1')).toBeVisible()
})

test('a failed operation shows its failure code', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, {
    operations: [operation('op-failed', { state: 'Failed', failureCode: 'bucket-denied' })],
  })

  await page.goto(view)

  await expect(page.getByTestId('backup-operation-op-failed')).toContainText('bucket-denied')
})

test('storage owned by GitOps cannot be disconnected here', async ({ page, api }) => {
  memberOf(api, alpha)
  const owned = destination('dest-git', {
    name: 'Declared S3',
    gitOps: {
      sourceId: 'source-1',
      sourceUrl: 'https://github.com/acme/platform',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  inventory(api, { destinations: [owned] })

  await page.goto(view)

  await expect(
    page.getByTestId(`backup-destination-${owned.id}`).getByRole('button', { name: 'Disconnect' }),
  ).toBeDisabled()
})

test('disconnecting storage is confirmed and sent with the reviewed revision', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  inventory(api)
  api.on('DELETE', `${root}/destinations/${s3.id}`, () => ({ status: 204 }))

  await page.goto(view)
  await page
    .getByTestId(`backup-destination-${s3.id}`)
    .getByRole('button', { name: 'Disconnect' })
    .click()
  const dialog = page.getByRole('dialog', { name: 'Disconnect Offsite S3?' })
  await expect(dialog).toContainText('Existing archives must retain an authorized destination.')
  api.json('GET', `${root}/destinations`, [])
  await dialog.getByRole('button', { name: 'Confirm' }).click()

  await expect(page.getByTestId(`backup-destination-${s3.id}`)).toHaveCount(0)
  const [request] = api.requestsTo('DELETE', `${root}/destinations/${s3.id}`)
  expect(request.query.get('expectedRevision')).toBe(String(s3.revision))
})

for (const theme of ['light', 'dark'] as const)
  test(`long storage locations fit a phone and stay readable in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await page.setViewportSize(mobile)
    await useTheme(page, theme)
    memberOf(api, alpha)
    const long = destination('dest-long', {
      name: 'Offsite '.repeat(8),
      endpoint: `https://${'storage-gateway.'.repeat(5)}example.com`,
      prefix: 'tenant/'.repeat(12),
    })
    inventory(api, { destinations: [long, s3] })

    await page.goto(view)
    await expect(page.getByTestId(`backup-destination-${long.id}`)).toBeVisible()

    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })
