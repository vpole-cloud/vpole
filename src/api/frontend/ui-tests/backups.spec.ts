// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { backupArchive, backupDestination, backupOperation, backupPolicy } from './support/backups'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectSelectedSectionVisible,
  mobile,
  namesSection,
  useTheme,
} from './support/layout'
import {
  availableComputeProfile,
  availableStorageProfile,
  postgresCluster,
  resourceGroup,
} from './support/resources'
import { tenantSecret } from './support/secrets'
import { ada, alpha, beta, memberOf, page as pageOf } from './support/world'

const root = '/api/v1/backups'
const orders = resourceGroup('group-orders', { name: 'Orders' })
const s3 = backupDestination('dest-s3', {
  name: 'offsite-s3',
  resourceGroupId: orders.id,
  isolationScopeId: orders.defaultIsolationScopeId,
})
const at = (hoursAgo: number) => new Date(Date.now() - hoursAgo * 60 * 60 * 1000).toISOString()

/** One database with backups and one without; every list can be replaced. */
const world = (
  api: FakePoleApi,
  {
    destinations = [s3] as object[],
    policies = [
      backupPolicy('nightly', { walArchivingStatus: 'Healthy', lastSuccessfulBackupAt: at(0.2) }),
    ] as object[],
    archives = [backupArchive('archive-orders', { active: true })] as object[],
    operations = [] as object[],
    copies = [
      { backupId: 'copy-new', completedAt: '2026-11-02T03:00:00Z' },
      { backupId: 'copy-old', completedAt: '2026-11-01T03:00:00Z' },
    ],
    databases = [
      postgresCluster('pg-orders', orders, { name: 'orders' }),
      postgresCluster('pg-staging', orders, { name: 'staging' }),
    ] as object[],
  } = {},
) => {
  const state = { destinations, policies, archives, operations, copies }
  api.on('GET', '/api/v1/resource-groups', (request) => ({ body: pageOf(request, [orders]) }))
  api.on('GET', '/api/v1/postgres', (request) => ({ body: pageOf(request, databases) }))
  api.on('GET', `${root}/destinations`, () => ({ body: state.destinations }))
  api.on('GET', `${root}/policies`, () => ({ body: state.policies }))
  api.on('GET', `${root}/archives`, () => ({ body: state.archives }))
  api.on('GET', `${root}/operations`, () => ({
    body: { items: state.operations, nextCursor: null },
  }))
  api.on('GET', /^\/api\/v1\/backups\/archives\/[^/]+\/backups$/, () => ({ body: state.copies }))
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  api.json('GET', '/api/v1/secrets', {
    items: [tenantSecret('secret-s3', orders, { name: 'storage-keys' })],
    nextCursor: null,
  })
  return state
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('an owner sees which databases are protected, the storage and the history', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  world(api, { operations: [backupOperation('op-1')] })
  const main = page.getByRole('main')

  await page.goto('/backups')
  await expect(page.getByTestId('backup-database-pg-orders')).toContainText('Protected')
  await expect(page.getByTestId('backup-database-pg-staging')).toContainText('Not protected')

  await main.getByRole('link', { name: 'Storage', exact: true }).click()
  await expect(page).toHaveURL('/backups/storage')
  await expect(page.getByTestId(`backup-destination-${s3.id}`)).toContainText(
    's3.example.com/pole-backups/tenant-a',
  )
  await main.getByRole('link', { name: 'History', exact: true }).click()
  await expect(page.getByTestId('backup-operation-op-1')).toContainText('Running')
  // The three lists share one entry of the menu.
  await expect(
    page.getByRole('navigation', { name: 'Primary' }).getByRole('link', { name: 'Backups' }),
  ).toHaveAttribute('aria-current', 'page')
  await page.goBack()
  await expect(page).toHaveURL('/backups/storage')
})

test('a viewer sees the copies but no action', async ({ page, api }) => {
  memberOf(api, { ...beta, isDefault: true })
  world(api)

  await page.goto('/backups/pg-orders')

  await expect(page.getByTestId('backup-copy-copy-new')).toBeVisible()
  for (const action of ['Back up now', 'More actions'])
    await expect(page.getByRole('button', { name: action })).toHaveCount(0)
  await expect(page.getByRole('main').getByRole('link', { name: /^Restore/ })).toHaveCount(0)
  await page.goto(`/backups/storage/${s3.id}`)
  await expect(page.getByRole('heading', { name: s3.name })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Disconnect' })).toHaveCount(0)
})

test('a platform administrator who is a viewer cannot restore or remove copies', async ({
  page,
  api,
  signIn,
}) => {
  await signIn({ ...ada, roles: ['pole-platform-admin'] })
  memberOf(api, { ...beta, isDefault: true })
  world(api, { policies: [], archives: [backupArchive('archive-retired')], databases: [] })

  await page.goto('/backups/pg-orders')

  await expect(page.getByTestId('backup-copy-copy-new')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Remove from vPole' })).toHaveCount(0)
  await expect(page.getByRole('main').getByRole('link', { name: /^Restore/ })).toHaveCount(0)
})

test('every page of a database keeps its address through Reload and Back', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  world(api)
  const sections = page.getByTestId('section-links')

  await page.goto('/backups')
  await page.getByRole('link', { name: 'orders', exact: true }).click()
  await expect(page).toHaveURL('/backups/pg-orders')
  await page
    .getByTestId('backup-copy-copy-old')
    .getByRole('link', { name: /^Restore/ })
    .click()
  await expect(page).toHaveURL('/backups/pg-orders/restore?from=archive-orders&copy=copy-old')
  await expect(page.getByLabel('Copy', { exact: true })).toHaveValue('copy-old')
  await page.reload()
  await expect(page.getByLabel('Copy', { exact: true })).toHaveValue('copy-old')
  await sections.getByRole('link', { name: 'Configuration' }).click()
  await page.reload()
  await expect(page.getByLabel('Cron schedule (UTC)')).toHaveValue('0 3 * * *')
  await page.goBack()
  await expect(page).toHaveURL(/\/restore\?/)
  await page.goBack()
  await page.goBack()
  await expect(page).toHaveURL('/backups')
})

test('the keyboard is enough to set up backups', async ({ page, api }) => {
  memberOf(api, alpha)
  const state = world(api)
  const created = backupPolicy('created', { resourceId: 'pg-staging', archiveId: 'archive-new' })
  api.on('POST', `${root}/policies`, () => {
    state.policies = [...state.policies, created]
    return { status: 201, body: { id: created.id, revision: created.revision } }
  })

  await page.goto('/backups')
  await page
    .getByTestId('backup-database-pg-staging')
    .getByRole('link', { name: 'Set up backups' })
    .focus()
  await page.keyboard.press('Enter')
  await expect(page.getByLabel('Database', { exact: true })).toHaveValue('pg-staging')
  await page.getByLabel('Database', { exact: true }).focus()
  await page.keyboard.press('Tab')
  await expect(page.getByRole('combobox', { name: 'Storage', exact: true })).toBeFocused()
  await page.keyboard.type('Off')
  await page.keyboard.press('Tab')
  await expect(page.getByLabel('Cron schedule (UTC)')).toBeFocused()
  await page.keyboard.press('Enter')

  await expect(page).toHaveURL('/backups/pg-staging')
  const [request] = api.requestsTo('POST', `${root}/policies`)
  expect(request.body).toMatchObject({
    name: 'staging-backups',
    service: { kind: 'PostgresCluster', name: 'staging' },
    destination: s3.name,
  })
  // Back leads to the list and not to the form that was sent.
  await page.goBack()
  await expect(page).toHaveURL('/backups')
})

test('stopping backups is asked first, and Escape cancels it', async ({ page, api }) => {
  memberOf(api, alpha)
  const state = world(api)
  api.on('DELETE', `${root}/policies/nightly`, () => {
    state.policies = []
    state.archives = [backupArchive('archive-orders')]
    return { status: 204 }
  })
  const more = page.getByRole('button', { name: 'More actions' })
  const dialog = page.getByRole('dialog', { name: 'Stop backups of orders?' })

  await page.goto('/backups/pg-orders')
  await more.focus()
  await page.keyboard.press('Enter')
  await page.getByRole('menuitem', { name: 'Stop backups' }).focus()
  await page.keyboard.press('Enter')
  await expect(dialog).toContainText('stay in the storage and can still be restored')
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
  expect(api.requestsTo('DELETE', `${root}/policies/nightly`)).toHaveLength(0)

  await more.click()
  await page.getByRole('menuitem', { name: 'Stop backups' }).click()
  await dialog.getByRole('button', { name: 'Stop backups' }).click()
  await expect(page.getByRole('main').getByText('Stopped', { exact: true })).toBeVisible()
  // The copies are still there to restore, and new backups can be set up.
  await expect(page.getByTestId('backup-copy-copy-new')).toBeVisible()
  await expect(page.getByRole('link', { name: 'Set up backups' })).toBeVisible()
  const [request] = api.requestsTo('DELETE', `${root}/policies/nightly`)
  expect(request.headers['if-match']).toBe('"nightly.1"')
})

for (const [reader, tenant, links] of [
  ['an owner', alpha, 1],
  ['a viewer', { ...beta, isDefault: true }, 0],
] as const)
  test(`the configuration of a database without backups says so to ${reader}`, async ({
    page,
    api,
  }) => {
    memberOf(api, tenant)
    world(api)
    const main = page.getByRole('main')

    await page.goto('/backups/pg-staging/configuration')

    await expect(main.getByText('staging has no backups')).toBeVisible()
    await expect(main).not.toContainText('read-only')
    const setup = main.getByRole('link', { name: 'Set up backups' })
    await expect(setup).toHaveCount(links)
    if (!links) return
    await setup.click()
    await expect(page.getByLabel('Database', { exact: true })).toHaveValue('pg-staging')
  })

test('restoring asks for another profile when the original one is gone', async ({ page, api }) => {
  memberOf(api, alpha)
  const archive = backupArchive('archive-orders', {
    active: true,
    computeProfile: { id: 'retired', name: 'Retired', cpuMillis: 500, memoryMi: 1024 },
  })
  world(api, { archives: [archive] })
  const restores = `${root}/archives/${archive.id}/restores`
  api.json('POST', restores, backupOperation('restore', { kind: 'Restore' }), 202)
  const main = page.getByRole('main')
  const restore = main.getByRole('button', { name: 'Restore to a new database' })

  await page.goto('/backups/pg-orders/restore')
  await main.getByLabel('Name', { exact: true }).fill('orders-copy')
  await expect(
    main.getByText('The original compute profile, Retired · 500 mCPU · 1024 MiB,'),
  ).toBeVisible()
  await expect(main.getByLabel('Storage profile')).toHaveValue(availableStorageProfile.id)
  await expect(restore).toBeDisabled()
  await main.getByLabel('Compute profile').selectOption(availableComputeProfile.id)
  await restore.click()
  await page.getByRole('dialog').getByRole('button', { name: 'Create and restore' }).click()

  await expect(page).toHaveURL('/backups/pg-orders/history')
  const [request] = api.requestsTo('POST', restores)
  expect(request.body).toMatchObject({
    name: 'orders-copy',
    backupId: 'copy-new',
    computeProfileId: availableComputeProfile.id,
  })
  expect(request.body).not.toHaveProperty('storageProfileId')
})

test('Back while the question about restoring is open keeps the form and restores only once', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const archive = backupArchive('archive-orders', { active: true })
  world(api, { archives: [archive] })
  const restores = `${root}/archives/${archive.id}/restores`
  let answer = () => {}
  const held = new Promise<void>((resolve) => (answer = resolve))
  api.on('POST', restores, async () => {
    await held
    return { status: 202, body: backupOperation('restore', { kind: 'Restore' }) }
  })
  const section = (name: string) =>
    page.getByTestId('section-links').getByRole('link', { name: new RegExp(`^${name}`) })
  const name = page.getByRole('main').getByLabel('Name', { exact: true })
  const question = page.getByRole('dialog', { name: 'Restore to orders-copy?' })
  const ask = () => page.getByRole('button', { name: 'Restore to a new database' }).click()

  await page.goto('/backups/pg-orders')
  await section('Restore').click()
  await name.fill('orders-copy')
  await ask()
  await expect(question).toBeVisible()
  await page.goBack()
  await section('Configuration').click()
  await expect(page).toHaveURL('/backups/pg-orders/configuration')
  await section('Restore').click()
  await expect(name).toHaveValue('orders-copy')
  await expect(question).toHaveCount(0)
  expect(api.requestsTo('POST', restores)).toHaveLength(0)

  await ask()
  await question.getByRole('button', { name: 'Create and restore' }).click()
  await expect.poll(() => api.requestsTo('POST', restores)).toHaveLength(1)
  await page.goBack()
  await section('Overview').click()
  await expect(page).toHaveURL('/backups/pg-orders')
  answer()
  await expect(page.getByText('vPole is restoring orders to orders-copy.')).toBeVisible()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect(api.requestsTo('POST', restores)).toHaveLength(1)
})

test('one failed list is reported while the others remain usable', async ({ page, api }) => {
  memberOf(api, alpha)
  world(api, { operations: [backupOperation('op-1')] })
  api.problem('GET', `${root}/policies`, 503, { detail: 'Policy store is unavailable.' })
  const main = page.getByRole('main')

  await page.goto('/backups')
  await expect(main.getByText('Databases could not be loaded')).toBeVisible()
  await expect(main.getByText('Policy store is unavailable.')).toBeVisible()
  await main.getByRole('link', { name: 'Storage', exact: true }).click()
  await expect(page.getByTestId(`backup-destination-${s3.id}`)).toBeVisible()
  await main.getByRole('link', { name: 'History', exact: true }).click()
  await expect(page.getByTestId('backup-operation-op-1')).toBeVisible()
})

test('a failed copy is explained with its code', async ({ page, api }) => {
  memberOf(api, alpha)
  world(api, {
    operations: [
      backupOperation('op-failed', {
        state: 'Failed',
        failureCode: 'bucket-denied',
        createdAt: at(0.1),
      }),
    ],
  })

  await page.goto('/backups/pg-orders')
  await expect(page.getByRole('main').getByText('Last copy failed')).toBeVisible()
  await expect(page.getByRole('main')).toContainText('bucket-denied')
  await page.goto('/backups/history')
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
  world(api, { destinations: [owned] })

  await page.goto(`/backups/storage/${owned.id}`)

  await expect(page.getByRole('main')).toContainText('Git manages this configuration.')
  await expect(page.getByRole('button', { name: 'Disconnect' })).toHaveCount(0)
})

test('disconnecting storage is confirmed and sent with the reviewed revision', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const state = world(api, { policies: [], archives: [] })
  api.on('DELETE', `${root}/destinations/${s3.name}`, () => {
    state.destinations = []
    return { status: 204 }
  })

  await page.goto(`/backups/storage/${s3.id}`)
  await page.getByRole('button', { name: 'Disconnect' }).click()
  const dialog = page.getByRole('dialog', { name: 'Disconnect offsite-s3?' })
  await expect(dialog).toContainText('The bucket, its files and the secret stay.')
  await dialog.getByRole('button', { name: 'Disconnect storage' }).click()

  await expect(page).toHaveURL('/backups/storage')
  await expect(page.getByText('No storages yet')).toBeVisible()
  const [request] = api.requestsTo('DELETE', `${root}/destinations/${s3.name}`)
  expect(request.headers['if-match']).toBe(`"${s3.id}.${s3.revision}"`)
})

test.describe('every Backups page fits desktop and phone', () => {
  const name = 'orders-database-of-the-shop-in-the-europe-west-region'
  const long = backupDestination('dest-s3', {
    name: 'Offsite '.repeat(8).trim(),
    endpoint: `https://${'storage-gateway.'.repeat(5)}example.com`,
    prefix: 'tenant/'.repeat(12),
  })
  const pages: Record<string, { url: string; heading: string }> = {
    databases: { url: '/backups', heading: 'Backups' },
    setup: { url: '/backups/new?database=pg-staging', heading: 'Set up backups' },
    database: { url: '/backups/pg-orders', heading: name },
    restore: { url: '/backups/pg-orders/restore', heading: name },
    configuration: { url: '/backups/pg-orders/configuration', heading: name },
    'no configuration': { url: '/backups/pg-staging/configuration', heading: 'staging' },
    'history of a database': { url: '/backups/pg-orders/history', heading: name },
    storages: { url: '/backups/storage', heading: 'Backup storage' },
    storage: { url: '/backups/storage/dest-s3', heading: long.name },
    'new storage': { url: '/backups/storage/new', heading: 'Connect storage' },
    history: { url: '/backups/history', heading: 'Backup history' },
  }
  for (const theme of ['light', 'dark'] as const)
    for (const [label, { url, heading }] of Object.entries(pages))
      test(`${label} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        memberOf(api, alpha)
        world(api, {
          destinations: [long],
          archives: [
            backupArchive('archive-orders', { active: true, resourceName: name }),
            backupArchive('archive-retired', { resourceName: name }),
          ],
          databases: [
            postgresCluster('pg-orders', orders, { name }),
            postgresCluster('pg-staging', orders, { name: 'staging' }),
          ],
          operations: [
            backupOperation('op-failed', {
              state: 'Failed',
              failureCode: 'backup-storage-access-denied',
              createdAt: at(0.1),
            }),
          ],
        })

        await page.goto(url)
        await expect(
          page.getByRole('main').getByRole('heading', { name: heading, exact: true }).first(),
        ).toBeVisible()
        await expect(page.getByRole('main').getByText(/^(Loading|Reading).*…$/)).toHaveCount(0)

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
          if (namesSection(url) && url.includes('pg-orders'))
            await expectSelectedSectionVisible(page)
        }
      })
})
