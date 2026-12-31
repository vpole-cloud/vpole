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
  namesSection,
  useTheme,
} from './support/layout'
import {
  auditPage,
  auditRecord,
  availableComputeProfile,
  observation,
  placement,
  postgresCluster,
  redisService,
  resourceGroup,
  running,
  serviceWorkspace,
  availableStorageProfile,
  largerComputeProfile,
} from './support/resources'
import { runtimeDiagnostics, runtimeInstance, runtimeLogStream } from './support/runtime'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

const endpoint = (protocol: string, port: number) => ({
  id: 'primary',
  displayName: 'Primary endpoint',
  protocol,
  transport: 'TCP',
  port,
  configuration: [
    {
      key: 'host',
      displayName: 'Host',
      value: 'primary.' + 'customer-data-group.'.repeat(3) + 'svc',
    },
  ],
})

test.describe('every PostgreSQL and Redis screen fits desktop and phone', () => {
  const group = resourceGroup('group-data', { name: 'customer-data-'.repeat(3) + 'group' })
  const postgresHost = 'orders.' + 'customer-data-group.'.repeat(3) + 'svc'
  const postgres = postgresCluster('pg-orders', group, {
    name: 'orders-'.repeat(5) + 'primary',
    placement: placement('pg-orders', group, {
      endpoints: [
        {
          kind: 'PostgreSql',
          host: postgresHost,
          port: 5432,
          scheme: 'postgresql',
        },
      ],
    }),
  })
  const instances = ['Running', 'Pending', 'Failed'].map((phase, index) => ({
    name: `${'orders-'.repeat(5)}primary-${index + 1}`,
    phase,
    ready: phase === 'Running',
    currentGeneration: true,
    restartCount: 0,
    reasons: phase === 'Failed' ? ['CreateContainerConfigError'] : [],
  }))
  const redis = redisService('rd-sessions', group, { name: 'sessions-'.repeat(5) + 'cache' })
  const stopping = redisService('rd-retired', group, {
    name: 'retired-'.repeat(5) + 'cache',
    revision: 3,
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
    deletionDeadlineUtc: '2099-01-01T00:00:00Z',
    placement: placement('rd-retired', group, {
      status: 'Reconciling',
      desiredGeneration: 2,
      observedGeneration: 1,
    }),
  })
  const stoppingDatabase = postgresCluster('pg-retired', group, {
    name: 'retired-'.repeat(5) + 'database',
    revision: 3,
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
    deletionDeadlineUtc: '2099-01-01T00:00:00Z',
  })
  const postgresActivity = auditRecord(
    { id: postgres.id, name: postgres.name, resourceGroupId: group.id },
    {
      actionId: 'pole/postgresql.connection-string-read',
      subjects: [
        {
          type: 'pole/postgresql',
          id: postgres.id,
          name: postgres.name,
          resourceGroupId: group.id,
        },
      ],
      changes: [],
      visibility: 'Administrators',
    },
  )
  const redisActivity = auditRecord(
    { id: redis.id, name: redis.name, resourceGroupId: group.id },
    {
      actionId: 'pole/redis.updated',
      subjects: [{ type: 'pole/redis', id: redis.id, name: redis.name, resourceGroupId: group.id }],
      changes: [
        { field: 'storage.sizeGb', values: { before: '5', after: '10' } },
        { field: 'computeProfile', values: { before: 'Small', after: 'Large' } },
        { field: 'tags', values: null },
      ],
    },
  )
  const workspace = (view: string, id: string, section: string) => `/${view}/${id}/${section}`

  const screens: Record<
    string,
    { url: string; heading: string; open?: (page: Page) => Promise<void> }
  > = {
    'postgres catalog': { url: '/postgres', heading: 'PostgreSQL databases' },
    'postgres create': {
      url: `/postgres/new`,
      heading: 'New database',
      open: async (page) => {
        await page.getByText('More settings').click()
        await page.getByRole('radio', { name: 'Set my own password' }).check()
        await page.getByLabel('Replication mode').selectOption('SynchronousHa')
        await expect(page.getByRole('radio', { name: 'Custom' })).toBeChecked()
      },
    },
    'postgres overview': {
      url: workspace('postgres', postgres.id, 'overview'),
      heading: postgres.name,
      open: async (page) => {
        await expect(page.getByText('CreateContainerConfigError')).toBeVisible()
        await page.getByRole('button', { name: 'Show credentials' }).click()
        await page.getByText('Deployment details').click()
        await expect(page.getByText('postgresql · TCP')).toBeVisible()
      },
    },
    'postgres deletion': {
      url: workspace('postgres', postgres.id, 'overview'),
      heading: `Delete ${postgres.name}?`,
      open: async (page) => {
        await page.getByRole('button', { name: 'More actions' }).click()
        await page.getByRole('menuitem', { name: 'Delete database' }).click()
        await expect(page.getByText('and 3 connections in groups you cannot see.')).toBeVisible()
      },
    },
    'postgres operations': {
      url: workspace('postgres', postgres.id, 'operations'),
      heading: 'Operations and health',
    },
    'postgres configuration': {
      url: workspace('postgres', postgres.id, 'configuration'),
      heading: 'Database configuration',
    },
    'postgres activity': {
      url: workspace('postgres', postgres.id, 'activity'),
      heading: postgres.name,
      open: (page) => expect(page.getByTestId(/^audit-record-/)).toBeVisible(),
    },
    'postgres credentials': {
      url: workspace('postgres', postgres.id, 'credentials'),
      heading: postgres.name,
    },
    'redis catalog': { url: '/redis', heading: 'Redis services' },
    'redis create': {
      url: `/redis/new`,
      heading: 'New Redis service',
    },
    'redis overview': { url: workspace('redis', redis.id, 'overview'), heading: redis.name },
    'redis operations': {
      url: workspace('redis', redis.id, 'operations'),
      heading: 'Operations and health',
    },
    'redis configuration': {
      url: workspace('redis', redis.id, 'configuration'),
      heading: redis.name,
    },
    'redis configuration with changes': {
      url: workspace('redis', redis.id, 'configuration'),
      heading: redis.name,
      open: async (page) => {
        await page.getByLabel('Compute profile').selectOption(largerComputeProfile.id)
        await page.getByRole('textbox', { name: 'Tags' }).fill('sessions-'.repeat(8))
        await expect(page.getByRole('button', { name: 'Save and restart' })).toBeVisible()
      },
    },
    'redis activity': {
      url: workspace('redis', redis.id, 'activity'),
      heading: redis.name,
      open: (page) => expect(page.getByTestId(/^audit-record-/)).toBeVisible(),
    },
    'redis deletion': {
      url: workspace('redis', redis.id, 'overview'),
      heading: `Delete ${redis.name}?`,
      open: async (page) => {
        await page.getByRole('button', { name: 'More actions' }).click()
        await page.getByRole('menuitem', { name: 'Delete Redis' }).click()
        await expect(page.getByText('and 3 connections in groups you cannot see.')).toBeVisible()
      },
    },
    'postgres stopping after its deletion': {
      url: workspace('postgres', stoppingDatabase.id, 'overview'),
      heading: stoppingDatabase.name,
      // Its deployment is applied, and an instance still runs.
      open: (page) => expect(page.getByText('PostgreSQL is still stopping.')).toBeVisible(),
    },
    'postgres erasure': {
      url: workspace('postgres', stoppingDatabase.id, 'overview'),
      heading: `Erase ${stoppingDatabase.name} now?`,
      open: (page) => page.getByRole('button', { name: 'Erase now' }).click(),
    },
    'redis stopping after its deletion': {
      url: workspace('redis', stopping.id, 'overview'),
      heading: stopping.name,
      open: (page) => expect(page.getByText('Redis is still stopping.')).toBeVisible(),
    },
    'redis erasure': {
      url: workspace('redis', stopping.id, 'overview'),
      heading: `Erase ${stopping.name} now?`,
      open: (page) => page.getByRole('button', { name: 'Erase now' }).click(),
    },
  }

  const world = (api: FakePoleApi) => {
    memberOf(api, alpha)
    serviceWorkspace(api, group, [])
    api.on('GET', '/api/v1/postgres', (request) => ({
      body: pageOf(request, [postgres, stoppingDatabase]),
    }))
    api.json('GET', `/api/v1/postgres/${postgres.id}`, postgres)
    api.json('GET', `/api/v1/postgres/${stoppingDatabase.id}`, stoppingDatabase)
    api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
    api.json('GET', '/api/v1/compute-profiles/available', [
      availableComputeProfile,
      largerComputeProfile,
    ])
    api.on('GET', '/api/v1/redis-services', (request) => ({
      body: pageOf(request, [redis, stopping]),
    }))
    api.json('GET', `/api/v1/redis-services/${redis.id}`, redis)
    api.json('GET', `/api/v1/redis-services/${stopping.id}`, stopping)
    for (const [route, type, item] of [
      ['postgres', 'pole/postgresql', postgres],
      ['redis-services', 'pole/redis', redis],
    ] as const)
      api.json('GET', `/api/v1/${route}/${item.name}/deletion`, {
        confirmation: 'reviewed',
        visible: Array.from({ length: 12 }, (_, index) => ({
          id: `connection-${index}`,
          name: `${item.name}-of-${'the-storefront-'.repeat(3)}${index}`,
          source: { resourceType: 'pole/web-service', resourceId: 'web', name: 'storefront' },
          destination: { resourceType: type, resourceId: item.id, name: item.name },
        })),
        hiddenCount: 3,
      })
    running(
      api,
      'pole/postgresql',
      postgres,
      group.id,
      [postgres.placement],
      [endpoint('postgresql', 5432)],
    )
    running(api, 'pole/redis', redis, group.id, [redis.placement], [endpoint('redis', 6379)])
    running(api, 'pole/redis', stopping, group.id, [stopping.placement], [])
    running(api, 'pole/postgresql', stoppingDatabase, group.id, [stoppingDatabase.placement], [])
    // The page trusts only a fresh look at the instances.
    api.on(
      'GET',
      `/api/v1/resource-deployments/${stoppingDatabase.placement.deploymentId}/observation`,
      () => ({
        body: {
          ...observation(stoppingDatabase.placement),
          checkedAtUtc: new Date().toISOString(),
        },
      }),
    )
    api.on(
      'GET',
      `/api/v1/resource-deployments/${postgres.placement.deploymentId}/observation`,
      () => ({
        body: {
          ...observation(postgres.placement, {
            ready: false,
            desiredReplicas: 4,
            readyReplicas: 1,
            pods: instances,
          }),
          checkedAtUtc: new Date().toISOString(),
        },
      }),
    )
    api.json('GET', `/api/v1/postgres/${postgres.id}/connection-string`, {
      username: 'postgres',
      password: 'fakeFakeFakeFakeFakeFake',
      connectionString: `Host=${postgresHost};Port=5432;Username=postgres`,
    })
    api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
    api.on('GET', '/api/v1/audit-records/resource', (request) => ({
      body: auditPage([
        request.query.get('resourceType') === 'pole/redis' ? redisActivity : postgresActivity,
      ]),
    }))
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, screen] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        world(api)

        await page.goto(screen.url)
        await screen.open?.(page)
        await expect(
          page
            .getByRole('main')
            .getByRole('heading', { name: screen.heading, exact: true })
            .first(),
        ).toBeVisible()

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
          if (namesSection(screen.url)) await expectSelectedSectionVisible(page)
        }
      })
})

test.describe('a PostgreSQL database that is still being created fits desktop and phone', () => {
  const group = resourceGroup('group-data', { name: 'Customer data' })
  const postgres = postgresCluster('pg-new', group, {
    name: 'orders-primary',
    lifecycle: 'Prepared',
    placement: placement('pg-new', group, {
      status: 'Pending',
      observedGeneration: 0,
    }),
  })

  for (const theme of ['light', 'dark'] as const)
    test(`in the ${theme} theme`, async ({ page, api }) => {
      await useTheme(page, theme)
      memberOf(api, alpha)
      serviceWorkspace(api, group, [])
      api.on('GET', '/api/v1/postgres', (request) => ({ body: pageOf(request, [postgres]) }))
      api.json('GET', `/api/v1/postgres/${postgres.id}`, postgres)
      api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
      running(api, 'pole/postgresql', postgres, group.id, [])
      api.json(
        'GET',
        `/api/v1/resource-deployments/${postgres.placement.deploymentId}/observation`,
        {
          deploymentId: postgres.placement.deploymentId,
          deploymentRevision: 1,
          desiredGeneration: 1,
          checkedAtUtc: '2026-11-01T09:00:00Z',
          observationVersion: null,
          observation: {
            kind: 'Unavailable',
            reason: 'WorkloadNotFoundBecauseTheOperatorHasNotCreatedItYet',
          },
        },
      )

      await page.goto(`/postgres/${postgres.id}`)
      await expect(
        page.getByRole('main').getByRole('heading', { name: postgres.name, exact: true }).first(),
      ).toBeVisible()
      await expect(page.getByRole('main').getByTestId('deployment-status')).toHaveText('Creating')
      await expect(
        page.getByText('The address appears when the database is deployed.'),
      ).toBeVisible()

      for (const viewport of [desktop, mobile]) {
        await page.setViewportSize(viewport)
        await expectFitsViewport(page)
        await expectReadableText(page.getByRole('main'))
        await expectSelectedSectionVisible(page)
      }
    })
})

test('the Redis list shows its services', async ({ page, api }) => {
  const group = resourceGroup('group-data', { name: 'Customer data' })
  const redis = redisService('rd-sessions', group, { name: 'sessions-cache' })
  memberOf(api, alpha)
  serviceWorkspace(api, group, [])
  api.on('GET', '/api/v1/redis-services', (request) => ({ body: pageOf(request, [redis]) }))

  await page.goto('/redis')

  await expect(page.getByRole('main').getByText('sessions-cache')).toBeVisible()
  await expect(page.getByText('Page 1 of 1').first()).toBeVisible()
})

test('a deleted Redis is restored and erased by its name, at the version the console showed', async ({
  page,
  api,
}) => {
  const group = resourceGroup('group-data', { name: 'Customer data' })
  const redis = redisService('rd-retired', group, {
    name: 'retired-cache',
    revision: 3,
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
    deletionDeadlineUtc: '2099-01-01T00:00:00Z',
  })
  memberOf(api, alpha)
  serviceWorkspace(api, group, [])
  api.on('GET', '/api/v1/redis-services', (request) => ({ body: pageOf(request, [redis]) }))
  api.json('GET', `/api/v1/redis-services/${redis.id}`, redis)
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  running(api, 'pole/redis', redis, group.id, [redis.placement])
  for (const operation of ['restore', 'erase'])
    api.on('POST', `/api/v1/redis-services/${redis.name}/${operation}`, () => ({
      status: 202,
      body: {
        id: redis.id,
        placement: redis.placement,
        ...(operation === 'restore' && { lostConnections: { visible: [], hiddenCount: 0 } }),
      },
    }))
  const sent = (operation: string) =>
    api.requestsTo('POST', `/api/v1/redis-services/${redis.name}/${operation}`)

  await page.goto(`/redis/${redis.id}`)
  await page.getByRole('button', { name: 'Restore service' }).click()
  await expect.poll(() => sent('restore').length).toBe(1)
  await page.getByRole('button', { name: 'Erase now' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Erase for good' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)

  for (const [request] of [sent('restore'), sent('erase')])
    expect(request.headers['if-match']).toBe(`"${redis.id}.3"`)
})

test('a deleted PostgreSQL is restored and erased by its name, at the version the console showed', async ({
  page,
  api,
}) => {
  const group = resourceGroup('group-data', { name: 'Customer data' })
  const database = postgresCluster('pg-retired', group, {
    name: 'retired-db',
    revision: 3,
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
    deletionDeadlineUtc: '2099-01-01T00:00:00Z',
  })
  memberOf(api, alpha)
  serviceWorkspace(api, group, [])
  api.on('GET', '/api/v1/postgres', (request) => ({ body: pageOf(request, [database]) }))
  api.json('GET', `/api/v1/postgres/${database.id}`, database)
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  running(api, 'pole/postgresql', database, group.id, [database.placement])
  for (const operation of ['restore', 'erase'])
    api.on('POST', `/api/v1/postgres/${database.name}/${operation}`, () => ({
      status: 202,
      body: {
        id: database.id,
        placement: database.placement,
        ...(operation === 'restore' && { lostConnections: { visible: [], hiddenCount: 0 } }),
      },
    }))
  const sent = (operation: string) =>
    api.requestsTo('POST', `/api/v1/postgres/${database.name}/${operation}`)

  await page.goto(`/postgres/${database.id}`)
  await page.getByRole('button', { name: 'Restore database' }).click()
  await expect.poll(() => sent('restore').length).toBe(1)
  await page.getByRole('button', { name: 'Erase now' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Erase for good' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)

  for (const [request] of [sent('restore'), sent('erase')])
    expect(request.headers['if-match']).toBe(`"${database.id}.3"`)
})

test.describe('Redis runtime logs fit desktop and phone', () => {
  const group = resourceGroup('group-data', { name: 'Customer data' })
  const redis = redisService('rd-sessions', group, { name: 'sessions-cache' })
  const deploymentId = redis.placement.deploymentId
  const instance = runtimeInstance(`sessions-cache-0-${'a'.repeat(30)}`, [
    { name: 'redis', kind: 'Application', previousAvailable: false },
    { name: 'metrics-exporter-with-a-long-name', kind: 'Application', previousAvailable: true },
  ])
  const diagnostics = (body: Record<string, unknown>) =>
    runtimeDiagnostics('pole/redis', redis.id, redis.placement, body)
  const available = diagnostics({
    kind: 'Available',
    instances: [instance],
    instancesTruncated: false,
    events: [
      {
        objectKind: 'Pod',
        objectName: instance.name,
        reason: 'BackOffPullingImageFromTheConfiguredRegistry',
        count: 3,
        lastSeenAtUtc: '2026-11-01T09:00:00Z',
      },
    ],
    eventsTruncated: false,
    eventsUnavailableReason: null,
  })
  const output =
    `1:M 01 Nov 2026 09:00:00.000 * Ready to accept connections tcp ${'x'.repeat(160)}\n`.repeat(3)

  const states: Record<string, { diagnostics: object; stream?: string; ready: string }> = {
    'recent output': {
      diagnostics: available,
      stream: runtimeLogStream(output, 'EndOfWindow'),
      ready: 'Ready to accept connections',
    },
    'a cluster outage while reading': {
      diagnostics: available,
      stream: runtimeLogStream(output, 'TargetUnavailable'),
      ready: 'The cluster could not be reached.',
    },
    'unavailable discovery': {
      diagnostics: diagnostics({ kind: 'Unavailable', reason: 'TargetUnavailable' }),
      ready: 'could not be reached',
    },
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, state] of Object.entries(states))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        memberOf(api, alpha)
        serviceWorkspace(api, group, [])
        api.on('GET', '/api/v1/redis-services', (request) => ({ body: pageOf(request, [redis]) }))
        api.json('GET', `/api/v1/redis-services/${redis.id}`, redis)
        api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
        running(api, 'pole/redis', redis, group.id, [redis.placement])
        api.json(
          'GET',
          `/api/v1/resource-deployments/${deploymentId}/diagnostics`,
          state.diagnostics,
        )
        if (state.stream)
          api.on('GET', `/api/v1/resource-deployments/${deploymentId}/runtime-logs`, () => ({
            headers: { 'Content-Type': 'application/x-ndjson' },
            text: state.stream,
          }))

        await page.goto(`/redis/${redis.id}/operations`)
        await page.getByRole('button', { name: 'Runtime logs and events' }).click()
        if (state.stream) {
          await page.getByLabel('Instance', { exact: true }).selectOption(instance.uid)
          await page.getByLabel('Container', { exact: true }).selectOption('redis')
          await page.getByRole('button', { name: 'Read recent logs' }).click()
        }
        await expect(page.getByTestId(`runtime-log-viewer-${deploymentId}`)).toContainText(
          state.ready,
        )

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
          await expectSelectedSectionVisible(page)
        }
      })
})
