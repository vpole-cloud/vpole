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
  auditRecord,
  placement,
  postgresCluster,
  redisService,
  resourceGroup,
  running,
  serviceWorkspace,
  availableStorageProfile,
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
  const postgres = postgresCluster('pg-orders', group, {
    name: 'orders-'.repeat(5) + 'primary',
  })
  const redis = redisService('rd-sessions', group, { name: 'sessions-'.repeat(5) + 'cache' })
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
  const workspace = (view: string, id: string, section: string) =>
    `/?view=${view}&resource=${id}&tenant=${alpha.id}&section=${section}`

  const screens: Record<
    string,
    { url: string; heading: string; open?: (page: Page) => Promise<void> }
  > = {
    'postgres catalog': { url: '/?view=postgres', heading: 'PostgreSQL databases' },
    'postgres create': {
      url: `/?view=postgres&resource=create&tenant=${alpha.id}`,
      heading: 'Create PostgreSQL database',
    },
    'postgres overview': {
      url: workspace('postgres', postgres.id, 'overview'),
      heading: postgres.name,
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
      heading: 'Activity',
    },
    'postgres credentials': {
      url: workspace('postgres', postgres.id, 'credentials'),
      heading: postgres.name,
    },
    'redis catalog': { url: '/?view=redis', heading: 'Redis services' },
    'redis create': {
      url: `/?view=redis&resource=create&tenant=${alpha.id}`,
      heading: 'Create Redis service',
    },
    'redis overview': { url: workspace('redis', redis.id, 'overview'), heading: redis.name },
    'redis operations': {
      url: workspace('redis', redis.id, 'operations'),
      heading: 'Operations and health',
    },
    'redis configuration': {
      url: workspace('redis', redis.id, 'configuration'),
      heading: 'Redis configuration',
    },
    'redis activity': { url: workspace('redis', redis.id, 'activity'), heading: 'Activity' },
    'redis deletion': {
      url: workspace('redis', redis.id, 'overview'),
      heading: `Delete ${redis.name}?`,
      open: async (page) => {
        await page.getByRole('button', { name: 'Delete Redis' }).click()
        await expect(page.getByText('and 3 connections in groups you cannot see.')).toBeVisible()
      },
    },
  }

  const world = (api: FakePoleApi) => {
    memberOf(api, alpha)
    serviceWorkspace(api, group, [])
    api.on('GET', '/api/v1/postgres', (request) => ({ body: pageOf(request, [postgres]) }))
    api.json('GET', `/api/v1/postgres/${postgres.id}`, postgres)
    api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
    api.on('GET', '/api/v1/redis-services', (request) => ({ body: pageOf(request, [redis]) }))
    api.json('GET', `/api/v1/redis-services/${redis.id}`, redis)
    api.json('GET', `/api/v1/redis-services/${redis.name}/deletion`, {
      confirmation: 'reviewed',
      visible: Array.from({ length: 12 }, (_, index) => ({
        id: `connection-${index}`,
        name: `sessions-of-${'the-storefront-'.repeat(3)}${index}`,
        source: { resourceType: 'pole/web-service', resourceId: 'web', name: 'storefront' },
        destination: { resourceType: 'pole/redis', resourceId: redis.id, name: redis.name },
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
    api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
    api.on('GET', '/api/v1/audit-records/resource', (request) => ({
      body: {
        items: [
          request.query.get('resourceType') === 'pole/redis' ? redisActivity : postgresActivity,
        ],
        nextCursor: null,
      },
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
          if (screen.url.includes('section=')) await expectSelectedSectionVisible(page)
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

      await page.goto(`/?view=postgres&resource=${postgres.id}&tenant=${alpha.id}&section=overview`)
      await expect(
        page.getByRole('main').getByRole('heading', { name: postgres.name, exact: true }).first(),
      ).toBeVisible()
      await expect(page.getByRole('main').getByText('Pending').first()).toBeVisible()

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

  await page.goto('/?view=redis')

  await expect(page.getByRole('main').getByText('sessions-cache')).toBeVisible()
  await expect(page.getByText('Page 1 of 1').first()).toBeVisible()
})

test.describe('Redis runtime logs fit desktop and phone', () => {
  const group = resourceGroup('group-data', { name: 'Customer data' })
  const redis = redisService('rd-sessions', group, { name: 'sessions-cache' })
  const deploymentId = redis.placement.deploymentId
  const instance = runtimeInstance(`sessions-cache-0-${'a'.repeat(30)}`, [
    { name: 'redis', kind: 'Main', previousAvailable: false },
    { name: 'metrics-exporter-with-a-long-name', kind: 'Main', previousAvailable: true },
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
    'a target outage while reading': {
      diagnostics: available,
      stream: runtimeLogStream(output, 'TargetUnavailable'),
      ready: 'This target could not be reached.',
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

        await page.goto(`/?view=redis&resource=${redis.id}&tenant=${alpha.id}&section=operations`)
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
