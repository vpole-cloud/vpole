// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { expectReasonInQuestion, refused } from './support/refusals'
import {
  availableComputeProfile,
  availableStorageProfile,
  largerComputeProfile,
  observation,
  placement,
  postgresCluster,
  resourceGroup,
  running,
  serviceWorkspace,
} from './support/resources'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const group = resourceGroup('group-data', { name: 'Customer data' })
const connectionString = '/api/v1/postgres/pg-orders/connection-string'
const applied = {
  endpoints: [
    {
      kind: 'PostgreSql',
      host: 'orders-rw.data.svc.cluster.local',
      port: 5432,
      scheme: 'postgresql',
    },
  ],
}
const pod = (name: string, ready: boolean, reasons: string[] = []) => ({
  name,
  phase: ready ? 'Running' : 'Pending',
  ready,
  currentGeneration: true,
  restartCount: 0,
  reasons,
})

const ready = { ready: true, readyReplicas: 1, pods: [pod('orders-1', true)] }

/** A tenant that can create a database; `become` changes the created one while its page is open. */
const world = (api: FakePoleApi, role: 'Owner' | 'Viewer' = 'Owner') => {
  let current = postgresCluster('pg-orders', group, {
    name: 'orders',
    placement: placement('pg-orders', group, { status: 'Pending', observedGeneration: 0 }),
  })
  let workload: Record<string, unknown> = ready
  memberOf(api, { ...alpha, role })
  serviceWorkspace(api, group, [])
  running(api, 'pole/postgresql', current, group.id, [current.placement])
  api.on('GET', '/api/v1/postgres', (request) => ({ body: pageOf(request, []) }))
  api.on('GET', '/api/v1/postgres/pg-orders', () => ({ body: current }))
  api.on('POST', '/api/v1/postgres', () => ({
    status: 202,
    body: { id: current.id, placement: current.placement },
  }))
  api.on('GET', '/api/v1/resource-deployments/pg-orders-deployment/observation', () => ({
    body: {
      ...observation(current.placement, workload),
      checkedAtUtc: new Date().toISOString(),
    },
  }))
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  const become = (changes: Record<string, unknown>, pods: Record<string, unknown> = workload) => {
    workload = pods
    current = { ...current, placement: placement('pg-orders', group, changes) }
  }
  return { become }
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('a name is enough to create a database, and its password can be copied when it is deployed', async ({
  page,
  api,
}) => {
  const { become } = world(api)
  api.on('GET', connectionString, () => {
    const [{ body }] = api.requestsTo('POST', '/api/v1/postgres')
    const { password } = body as { password: string }
    return { body: { username: 'postgres', password, connectionString: `Password=${password}` } }
  })
  const main = page.getByRole('main')

  // The whole form works from the keyboard.
  await page.goto('/postgres/new')
  await expect(main.getByText('Defaults: PostgreSQL 17')).toBeVisible()
  await main.getByLabel('Name', { exact: true }).focus()
  await page.keyboard.type('orders')
  await page.keyboard.press('Enter')

  const status = main.getByTestId('deployment-status')
  await expect(status).toHaveText('Creating')
  await expect(main.getByRole('button', { name: 'Show credentials' })).toBeDisabled()
  const [sent] = api.requestsTo('POST', '/api/v1/postgres')
  const { password, ...input } = sent.body as { password: string }
  expect(password).toMatch(/^[A-Za-z0-9]{24}$/)
  expect(input).toMatchObject({
    name: 'orders',
    instances: 1,
    replicationMode: 'Asynchronous',
    resourceGroup: 'Customer data',
    storage: { sizeGb: 10, profile: availableStorageProfile.technicalName },
    version: 17,
  })

  // The page follows the deployment by itself.
  become(applied, ready)
  await expect(status).toHaveText('Ready')
  await expect(main.getByText('orders-rw.data.svc.cluster.local')).toBeVisible()
  expect(api.requestsTo('GET', connectionString)).toHaveLength(0)
  await expect(main.getByText(password)).toHaveCount(0)

  await main.getByRole('button', { name: 'Show credentials' }).click()
  await expect(main.getByText(password, { exact: true })).toBeVisible()
  await page.evaluate(() => {
    const copied: string[] = []
    Object.assign(window, { copied })
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText: (text: string) => Promise.resolve(void copied.push(text)) },
    })
  })
  await main.getByRole('button', { name: 'Copy password' }).click()
  await expect(page.getByText('Password copied.')).toBeVisible()
  expect(await page.evaluate(() => (window as unknown as { copied: string[] }).copied)).toEqual([
    password,
  ])
  expect(
    await page.evaluate(() => JSON.stringify({ ...localStorage, ...sessionStorage }) + location),
  ).not.toContain(password)

  await main.getByRole('button', { name: 'Hide credentials' }).click()
  await expect(main.getByText(password)).toHaveCount(0)
})

test('a user who may not read the credentials still sees the address', async ({ page, api }) => {
  const { become } = world(api, 'Viewer')
  become(applied, ready)
  await page.goto('/postgres/pg-orders')
  const main = page.getByRole('main')
  await expect(main.getByText('orders-rw.data.svc.cluster.local')).toBeVisible()
  await expect(
    main.getByText('Your access does not include the user and the password'),
  ).toBeVisible()
  await expect(main.getByRole('button', { name: 'Show credentials' })).toHaveCount(0)
  await expect(main.getByRole('button', { name: 'More actions' })).toHaveCount(0)
})

test('two storage profiles without a default need a choice, and every setting of the API can be set', async ({
  page,
  api,
}) => {
  world(api)
  api.json(
    'GET',
    '/api/v1/storage-profiles',
    ['Standard', 'Fast'].map((displayName) => ({
      ...availableStorageProfile,
      id: displayName.toLowerCase(),
      technicalName: `${displayName.toLowerCase()}-disk`,
      displayName,
      isDefault: false,
    })),
  )
  const main = page.getByRole('main')
  await page.goto('/postgres/new')
  // The settings that need a choice are open, and the field says why.
  await expect(main.getByText('There is no default. Select one.')).toBeVisible()
  await main.getByLabel('Name', { exact: true }).fill('orders')
  await main.getByLabel('Storage profile').selectOption('fast')
  await main.getByRole('radio', { name: 'High availability' }).check()
  await expect(main.getByLabel('Instances', { exact: true })).toHaveValue('3')
  await main.getByLabel('Instances', { exact: true }).fill('5')
  await expect(main.getByRole('radio', { name: 'Custom' })).toBeChecked()
  await main.getByLabel('Version').selectOption('16')
  await main.getByLabel('Storage per instance (GiB)').fill('20')
  await main.getByRole('radio', { name: 'Set my own password' }).check()
  await main.getByLabel('Database password').fill('my-own-test-password')
  await expect(main.getByText('5 with 20 GiB each, 100 GiB in total')).toBeVisible()
  await main.getByRole('button', { name: 'Create database' }).click()
  await expect(main.getByTestId('deployment-status')).toBeVisible()
  expect(api.requestsTo('POST', '/api/v1/postgres')[0].body).toMatchObject({
    instances: 5,
    replicationMode: 'SynchronousHa',
    storage: { sizeGb: 20, profile: 'fast-disk' },
    version: 16,
    password: 'my-own-test-password',
  })
})

test('a refused amount of storage is explained at the field and keeps the draft', async ({
  page,
  api,
}) => {
  world(api)
  api.on('POST', '/api/v1/postgres', () => ({
    status: 422,
    body: {
      title: 'Quota exceeded',
      status: 422,
      code: 'quotas.reservation.exceeded',
      quota: 'StorageGb',
      limit: 30,
      requested: 36,
    },
  }))
  const main = page.getByRole('main')
  await page.goto('/postgres/new')
  await main.getByLabel('Name', { exact: true }).fill('orders')
  await main.getByRole('radio', { name: 'High availability' }).check()
  await main.getByLabel('Storage per instance (GiB)').fill('12')
  await main.getByRole('button', { name: 'Create database' }).click()

  await expect(
    main.getByText('This needs 36 GiB. The tenant quota for storage is 30 GiB'),
  ).toBeVisible()
  await expect(main.getByText('3 instances with 12 GiB each need 36 GiB.')).toBeVisible()
  await expect(main.getByLabel('Storage per instance (GiB)')).toHaveValue('12')
  await expectFitsViewport(page)
})

test('a database is changed and deleted by its name, at the version the console showed', async ({
  page,
  api,
}) => {
  const { become } = world(api)
  become(applied, ready)
  const database = '/api/v1/postgres/orders'
  api.json('GET', '/api/v1/compute-profiles/available', [
    availableComputeProfile,
    largerComputeProfile,
  ])
  api.json('GET', `${database}/deletion`, {
    confirmation: 'reviewed',
    visible: [
      {
        id: 'orders-data',
        name: 'orders-data',
        source: { resourceType: 'pole/web-service', resourceId: 'web', name: 'storefront' },
        destination: { resourceType: 'pole/postgresql', resourceId: 'pg-orders', name: 'orders' },
      },
    ],
    hiddenCount: 1,
  })
  for (const method of ['PUT', 'DELETE'] as const)
    api.on(method, database, () => ({
      status: 202,
      body: { id: 'pg-orders', placement: placement('pg-orders', group, applied) },
    }))

  await page.goto('/postgres/pg-orders/configuration')
  const main = page.getByRole('main')
  await main.getByLabel('Compute profile').selectOption(largerComputeProfile.id)
  await main.getByLabel('Storage per instance (GiB)').fill('40')
  await main.getByRole('button', { name: 'Save changes' }).click()
  await expect.poll(() => api.requestsTo('PUT', database)).toHaveLength(1)
  const [change] = api.requestsTo('PUT', database)
  expect(change.body).toEqual({
    placement: { computeProfile: largerComputeProfile.technicalName },
    storage: { sizeGb: 40 },
  })
  expect(change.headers['if-match']).toBe('"pg-orders.1"')

  await page.goto('/postgres/pg-orders')
  await main.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete database' }).click()
  const dialog = page.getByRole('dialog')
  await expect(dialog.getByText('orders-data')).toBeVisible()
  await expect(dialog.getByText('and 1 connection in groups you cannot see.')).toBeVisible()
  await dialog.getByRole('button', { name: 'Delete database' }).click()
  await expect(dialog).toHaveCount(0)
  const [deletion] = api.requestsTo('DELETE', database)
  expect(deletion.query.get('confirmedConnections')).toBe('reviewed')
  expect(deletion.headers['if-match']).toBe('"pg-orders.1"')
})

test('every state of the instances says in words what they do', async ({ page, api }) => {
  const { become } = world(api)
  const main = page.getByRole('main')
  const status = main.getByTestId('deployment-status')
  const states = [
    { workload: ready, status: 'Ready', tile: 'Instance 1Ready' },
    {
      workload: { ready: false, pods: [pod('orders-1', false, ['ContainerCreating'])] },
      status: 'Starting',
      tile: 'Instance 1Starting',
    },
    {
      workload: { ready: false, pods: [pod('orders-1', false, ['CrashLoopBackOff'])] },
      status: 'Not ready',
      tile: 'Instance 1Not readyThe container stops soon after each start. Its logs may say why.CrashLoopBackOff',
    },
    { workload: { ready: false, pods: [] }, status: 'Starting', tile: 'Instance 1Not started' },
  ]
  for (const state of states) {
    become(applied, state.workload)
    await page.goto('/postgres/pg-orders')
    await expect(status).toHaveText(state.status)
    await expect(main.getByRole('listitem').filter({ hasText: 'Instance 1' })).toHaveText(
      state.tile,
    )
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      for (const theme of ['light', 'dark'] as const) {
        await useTheme(page, theme)
        await expectReadableText(main)
      }
    }
  }
})

test('a refused password rotation is explained in the question and keeps the password', async ({
  page,
  api,
}) => {
  const { become } = world(api)
  become({ status: 'Applied', observedGeneration: 1 })
  api.on('PATCH', '/api/v1/postgres/pg-orders/password', refused('Another rotation still runs.'))
  await page.goto('/postgres/pg-orders/credentials')
  const password = page.getByLabel('New database password')
  await password.fill('abcdefghijklmnop12345678')
  await expectReasonInQuestion(page, {
    open: () => page.getByRole('button', { name: 'Rotate password' }).click(),
    confirm: 'Rotate password',
    reason: 'Another rotation still runs.',
  })
  await page.getByRole('button', { name: 'Cancel' }).click()
  await expect(password).toHaveValue('abcdefghijklmnop12345678')

  // Leaving the window closes the question and forgets the password, so the page has the reason.
  await page.getByRole('button', { name: 'Rotate password' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Rotate password' }).click()
  await expect(page.getByRole('dialog').getByRole('alert')).toBeVisible()
  await page.evaluate(() => window.dispatchEvent(new Event('blur')))
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(page.getByText('Another rotation still runs.')).toHaveCount(1)
  await password.fill('abcdefghijklmnop12345678')
  await page.getByRole('button', { name: 'Rotate password' }).click()
  await expect(page.getByRole('dialog')).toBeVisible()
  await expect(page.getByText('Another rotation still runs.')).toHaveCount(0)
})

test('Back with an open question cancels it, and the page and the draft stay usable', async ({
  page,
  api,
}) => {
  const { become } = world(api)
  become(applied)
  const section = (name: string) =>
    page.getByTestId('section-links').getByRole('link', { name: new RegExp(`^${name}`) })
  const instances = page.getByLabel('Instances')
  const question = page.getByRole('dialog', { name: 'Discard database changes?' })
  await page.goto('/postgres/pg-orders')
  await section('Configuration').click()
  await instances.fill('3')
  await page.getByRole('button', { name: 'Discard changes' }).click()
  // Another size of the window is no reason to end the question.
  for (const viewport of [mobile, desktop]) {
    await page.setViewportSize(viewport)
    await expect(question.getByRole('button', { name: 'Cancel' })).toBeFocused()
  }

  await page.goBack()
  await expect(page.getByRole('heading', { name: 'Connect', exact: true })).toBeVisible()
  await expect(page.getByRole('main')).toBeFocused()
  await section('Activity').click()
  await expect(page).toHaveURL('/postgres/pg-orders/activity')
  await expect(section('Activity')).toBeFocused()

  await page.goBack()
  await page.goForward()
  await section('Configuration').click()
  await expect(instances).toHaveValue('3')
  await expect(question).toHaveCount(0)
  await page.getByRole('button', { name: 'Discard changes' }).click()
  await expect(question).toBeVisible()
  expect(api.requestsTo('PUT', /postgres/)).toHaveLength(0)
})
