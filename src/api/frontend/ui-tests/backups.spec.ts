// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { backupArchive, backupDestination, backupOperation, backupPolicy } from './support/backups'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { availableComputeProfile, availableStorageProfile } from './support/resources'
import { ada, alpha, beta, memberOf, noResourceGroups } from './support/world'

const root = '/api/v1/backups'
const view = '/?view=backups'
const at = '2026-11-01T09:00:00Z'

const s3 = backupDestination('dest-s3', { name: 'Offsite S3' })
const nightly = backupPolicy('nightly', { name: 'Nightly orders', suspended: true })

const inventory = (
  api: FakePoleApi,
  { destinations = [s3], policies = [nightly], operations = [backupOperation('op-1')] } = {},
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
  api.json('GET', `${root}/archives`, [backupArchive('archive-retired')])
  api.json('GET', `${root}/archives/archive-retired/backups`, [
    { backupId: 'backup-1', completedAt: at },
  ])

  await page.goto(view)
  await page.getByLabel('Source archive').selectOption('archive-retired')

  await expect(page.getByRole('button', { name: 'Refresh backup list' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Forget retired archive' })).toHaveCount(0)
  await expect(page.getByLabel('New cluster name')).toHaveCount(0)
})

test('restoring asks for another profile when the original one is gone', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api)
  const archive = backupArchive('archive-orders', {
    computeProfile: { id: 'retired', name: 'Retired', cpuMillis: 500, memoryMi: 1024 },
  })
  const restores = `${root}/archives/${archive.id}/restores`
  api.json('GET', `${root}/archives`, [archive])
  api.json('GET', `${root}/archives/${archive.id}/backups`, [
    { backupId: 'backup-1', completedAt: at },
  ])
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  api.json('POST', restores, backupOperation('restore', { kind: 'Restore' }), 202)

  await page.goto(view)
  await page.getByLabel('Source archive').selectOption(archive.id)
  await page.getByLabel('New cluster name').fill('orders-copy')

  await expect(
    page.getByText('The original compute profile, Retired · 500 mCPU · 1024 MiB,'),
  ).toBeVisible()
  await expect(page.getByLabel('Storage profile')).toHaveValue(availableStorageProfile.id)
  const restore = page.getByTestId('backup-copy-backup-1').getByRole('button', { name: 'Restore' })
  await expect(restore).toBeDisabled()
  await page.getByLabel('Compute profile').selectOption(availableComputeProfile.id)
  await restore.click()
  await page.getByRole('dialog').getByRole('button', { name: 'Confirm' }).click()

  await expect.poll(() => api.requestsTo('POST', restores).length).toBe(1)
  const [request] = api.requestsTo('POST', restores)
  expect(request.body).toMatchObject({
    name: 'orders-copy',
    computeProfileId: availableComputeProfile.id,
  })
  expect(request.body).not.toHaveProperty('storageProfileId')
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
    operations: [backupOperation('op-failed', { state: 'Failed', failureCode: 'bucket-denied' })],
  })

  await page.goto(view)

  await expect(page.getByTestId('backup-operation-op-failed')).toContainText('bucket-denied')
})

test('storage owned by GitOps cannot be disconnected here', async ({ page, api }) => {
  memberOf(api, alpha)
  const owned = backupDestination('dest-git', {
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
    const long = backupDestination('dest-long', {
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
