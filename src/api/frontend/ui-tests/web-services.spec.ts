// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { Tenant } from '../src/types'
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
  registration,
  resourceGroup,
  running,
  serviceChange,
  serviceWorkspace,
  webService,
} from './support/resources'
import { secretUsage, tenantSecret } from './support/secrets'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const services = '/api/v1/web-services'
const groups = '/api/v1/resource-groups'
const applications = resourceGroup('group-apps', { name: 'Applications', resourceCount: 1 })
const checkout = webService('svc-checkout', applications, { name: 'checkout' })
const catalog = '/web-services'

const inventory = (
  api: FakePoleApi,
  items: ReturnType<typeof webService>[],
  totalCount = items.length,
) => api.on('GET', services, (request) => ({ body: { ...pageOf(request, items), totalCount } }))

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  api.on('GET', groups, (request) => ({ body: pageOf(request, [applications]) }))
})

test('the inventory lists each service with its state, group and address', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  inventory(api, [checkout])

  await page.goto(catalog)

  const row = page.getByTestId(`resource-row-${checkout.id}`)
  await expect(row.getByRole('link', { name: 'checkout' })).toBeVisible()
  await expect(row).toContainText('Applications')
  await expect(row).toContainText('Private')
  await expect(row.getByTestId('deployment-status')).toBeVisible()
  await expect(page.getByRole('link', { name: 'New service' })).toBeVisible()
})

test('a connection is created and deleted by name, and a changed one is confirmed again', async ({
  page,
  api,
}) => {
  const connections = '/api/v1/resource-connections'
  const cache = { id: 'redis-cache', name: 'orders-cache' }
  let listed: { id: string; name: string; generation: number }[] = []
  memberOf(api, alpha)
  serviceWorkspace(api, applications, [checkout])
  running(
    api,
    'pole/redis',
    cache,
    applications.id,
    [],
    [
      {
        id: 'redis',
        displayName: 'Redis',
        protocol: 'redis',
        transport: 'TCP',
        port: 6379,
        configuration: [],
      },
    ],
  )
  api.on('GET', `${groups}/${applications.id}/resources`, (request) => ({
    body: pageOf(request, [
      registration('pole/web-service', checkout),
      registration('pole/redis', cache),
    ]),
  }))
  api.on('GET', connections, (request) => ({
    body: pageOf(
      request,
      listed.map((item) => ({
        ...item,
        sourceResourceType: 'pole/web-service',
        sourceResourceId: checkout.id,
        sourceResourceGroupId: applications.id,
        destinationResourceType: 'pole/redis',
        destinationResourceId: cache.id,
        destinationResourceGroupId: applications.id,
        endpointId: 'redis',
        status: 'Applied',
        targets: [],
        gitOps: null,
      })),
    ),
  }))
  api.on('POST', connections, () => {
    listed = [{ id: 'connection-1', name: 'checkout-cache', generation: 1 }]
    return { status: 202, body: { ...listed[0], endpointId: 'redis', status: 'Pending' } }
  })
  api.on('DELETE', `${connections}/checkout-cache`, (request) => {
    if (request.headers['if-match'] === '"connection-1.2"') {
      listed = []
      return { status: 202, body: { id: 'connection-1', generation: 3, status: 'Deleting' } }
    }
    listed = [{ ...listed[0], generation: 2 }]
    return { status: 412, body: { title: 'Connection changed after you read it', status: 412 } }
  })

  await page.goto(`${catalog}/${checkout.id}/connections`)
  await page.getByLabel('Destination resource', { exact: true }).selectOption(cache.name)
  await page.getByLabel('Connection endpoint').selectOption('redis')
  await page.getByLabel('Connection name').fill('checkout-cache')
  await page.getByRole('button', { name: 'Create network access' }).click()
  await page.getByRole('button', { name: 'Disconnect network access' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByRole('button', { name: 'Disconnect network' }).click()

  await expect(dialog).toContainText('changed after you opened it')
  await dialog.getByRole('button', { name: 'Disconnect network' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(page.getByText('No network access declared.')).toBeVisible()

  const [creation] = api.requestsTo('POST', connections)
  expect(creation.body).toEqual({
    name: 'checkout-cache',
    source: { kind: 'WebService', name: 'checkout' },
    destination: { kind: 'RedisService', name: 'orders-cache' },
    endpoint: 'redis',
  })
  expect(
    api
      .requestsTo('DELETE', `${connections}/checkout-cache`)
      .map((request) => request.headers['if-match']),
  ).toEqual(['"connection-1.1"', '"connection-1.2"'])
})

test('a viewer cannot create or delete services', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  serviceWorkspace(api, applications, [checkout])

  await page.goto(catalog)
  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect(page.getByRole('link', { name: 'New service' })).toHaveCount(0)
  await page.getByRole('link', { name: 'checkout' }).click()

  await expect(page.getByRole('heading', { name: 'Running now' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'More actions' })).toHaveCount(0)
})

test('an empty tenant is invited to create its first service', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [])

  await page.goto(catalog)

  await expect(page.getByText('No web services yet')).toBeVisible()
  await expect(
    page.getByText(
      'A web service runs your code or a container image and can have a public address.',
    ),
  ).toBeVisible()
  await expect(page.getByRole('link', { name: 'New service' })).toBeVisible()
})

test('a search sends the term and reports no matches', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.on('GET', services, (request) =>
    request.query.get('search')
      ? { body: pageOf(request, []) }
      : { body: pageOf(request, [checkout]) },
  )

  await page.goto(catalog)
  await page.getByRole('textbox', { name: 'Search' }).fill('  billing  ')
  await page.getByRole('button', { name: 'Search', exact: true }).click()

  await expect(page.getByText('No web service matches “billing”')).toBeVisible()
  const searched = api.requestsTo('GET', services).at(-1)!
  expect(searched.query.get('search')).toBe('billing')
  expect(searched.query.get('pageNumber')).toBe('1')
})

test('a failed inventory can be retried', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.problem('GET', services, 503, { detail: 'Inventory is unavailable.' }, 1)

  await page.goto(catalog)
  await expect(page.getByText('Web services could not be loaded')).toBeVisible()
  await page.getByRole('button', { name: 'Try again' }).click()

  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect(page.getByText('Web services could not be loaded')).toHaveCount(0)
})

test('paging requests the next page of services', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout], 20)

  await page.goto(catalog)
  // The resource tree beside the inventory pages separately.
  await page.getByRole('main').getByRole('button', { name: 'Next page' }).click()

  await expect
    .poll(() => api.requestsTo('GET', services).map((request) => request.query.get('pageNumber')))
    .toContain('2')
})

test('deleting a service asks for confirmation and removes it', async ({ page, api }) => {
  memberOf(api, alpha)
  serviceWorkspace(api, applications, [checkout])
  api.json(
    'DELETE',
    `${services}/${checkout.id}`,
    { id: checkout.id, placement: checkout.placement },
    202,
  )

  await page.goto(`${catalog}/${checkout.id}`)
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete service' }).click()
  inventory(api, [])
  api.json('GET', `${services}/${checkout.id}`, { ...checkout, lifecycle: 'Deleting' })
  await page
    .getByRole('dialog', { name: 'Delete checkout?' })
    .getByRole('button', { name: 'Delete service' })
    .click()

  await expect(page.getByText('This service is being deleted.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'More actions' })).toHaveCount(0)
  api.problem('GET', `${services}/${checkout.id}`, 404, { detail: 'Not found.' })
  await expect(page.getByRole('heading', { name: 'This web service was deleted' })).toBeVisible()
  await page.getByRole('main').getByRole('link', { name: 'Web services' }).first().click()
  await expect(page.getByText('No web services yet')).toBeVisible()
  expect(api.requestsTo('DELETE', `${services}/${checkout.id}`)).toHaveLength(1)
})

test('a failed deletion keeps the dialog open with the reason', async ({ page, api }) => {
  memberOf(api, alpha)
  serviceWorkspace(api, applications, [checkout])
  api.problem('DELETE', `${services}/${checkout.id}`, 409, {
    detail: 'The service has active deployments.',
  })

  await page.goto(`${catalog}/${checkout.id}`)
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete service' }).click()
  const dialog = page.getByRole('dialog', { name: 'Delete checkout?' })
  await dialog.getByRole('button', { name: 'Delete service' }).click()

  await expect(dialog.getByText('The service has active deployments.')).toBeVisible()
  // Another attempt starts without the old reason.
  await dialog.getByRole('button', { name: 'Cancel' }).click()
  await expect(page.getByText('The service has active deployments.')).toHaveCount(0)
})

for (const theme of ['light', 'dark'] as const)
  test(`long service names fit a phone and stay readable in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await page.setViewportSize(mobile)
    await useTheme(page, theme)
    memberOf(api, alpha)
    const long = webService('svc-long', applications, {
      name: 'payments-'.repeat(6) + 'gateway',
      spec: {
        ...checkout.spec,
        image: {
          server: 'registry.example.com',
          name: 'team/'.repeat(10) + 'image',
          tag: 'v'.repeat(60),
        },
      },
    })
    inventory(api, [long, checkout])

    await page.goto(catalog)
    await expect(page.getByTestId(`resource-row-${long.id}`)).toBeVisible()

    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })

test.describe('every web service and resource group screen fits desktop and phone', () => {
  const group = resourceGroup('group-long', {
    name: 'platform-'.repeat(5) + 'group',
    description: 'A resource group whose description keeps going '.repeat(4),
    tags: ['production', 'customer-facing', 'pci-scope', 'europe-west'],
    resourceCount: 2,
  })
  const long = webService('svc-long', group, {
    name: 'payments-'.repeat(5) + 'gateway',
    spec: {
      ...checkout.spec,
      image: {
        server: 'registry.example.com',
        name: 'platform/'.repeat(6) + 'payments-gateway',
        tag: 'release-' + '2026.11.01-'.repeat(4) + 'rc1',
      },
    },
  })
  const resource = (section: string) => `${catalog}/${long.id}/${section}`
  const screens: Record<
    string,
    {
      url: string
      heading: string
      /** The member's tenant role; an owner by default. */
      member?: Tenant
      open?: (page: Page) => Promise<void>
    }
  > = {
    'tenant overview': { url: '/', heading: 'Control plane' },
    catalog: { url: catalog, heading: 'Web services' },
    'new service': {
      url: catalog,
      heading: 'Create a web service',
      open: async (page) => {
        await expect(page.getByTestId(`resource-row-${long.id}`)).toBeVisible()
        await expect(page).toHaveURL(catalog)
        await page.getByRole('main').getByRole('link', { name: 'New service' }).click()
      },
    },
    overview: {
      url: resource('overview'),
      heading: 'Running now',
    },
    deployments: {
      url: resource('deployments'),
      heading: 'Create the service',
    },
    configuration: {
      url: resource('configuration'),
      heading: 'Service configuration',
    },
    connections: {
      url: resource('connections'),
      heading: 'Application dependencies',
    },
    logs: {
      url: resource('logs'),
      heading: 'Operations and health',
    },
    activity: {
      url: resource('activity'),
      heading: long.name,
      open: (page) => expect(page.getByTestId(/^audit-record-/)).toBeVisible(),
    },
    'activity as a viewer': {
      url: resource('activity'),
      heading: long.name,
      open: (page) => expect(page.getByTestId(/^audit-record-/)).toBeVisible(),
      member: { ...alpha, role: 'Viewer' },
    },
    'overview as a viewer': {
      url: resource('overview'),
      heading: 'Running now',
      member: { ...alpha, role: 'Viewer' },
    },
    'logs as a viewer': {
      url: resource('logs'),
      heading: 'Operations and health',
      member: { ...alpha, role: 'Viewer' },
    },
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, screen] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        memberOf(api, screen.member ?? alpha)
        serviceWorkspace(api, group, [long, checkout])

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

test.describe('web service operation, release and dependency states fit desktop and phone', () => {
  const group = resourceGroup('group-apps', { name: 'Applications', resourceCount: 1 })
  const secret = tenantSecret('secret-db', group, {
    name: 'payments-database-credentials-for-the-europe-west-cluster',
  })
  const service = webService('svc', group, {
    name: 'payments-gateway',
    activeRevision: 4,
    spec: {
      ...checkout.spec,
      config: {
        ...checkout.spec.config,
        secretEnvironmentReferences: {
          PAYMENTS_DATABASE_PASSWORD_FOR_THE_PRIMARY_REGION: {
            secretId: secret.id,
            key: 'DATABASE_PASSWORD',
          },
        },
      },
    },
  })
  const { placement } = service
  const section = (name: string) => `${catalog}/${service.id}/${name}`

  const observationPath = `/api/v1/resource-deployments/${placement.deploymentId}/observation`
  const notReady = {
    deploymentId: placement.deploymentId,
    deploymentRevision: placement.deploymentRevision,
    desiredGeneration: placement.desiredGeneration,
    checkedAtUtc: '2026-11-01T09:00:00Z',
    observationVersion: 2,
    observation: {
      kind: 'Observed',
      ready: false,
      rolloutCurrent: true,
      desiredReplicas: 2,
      currentReplicas: 2,
      updatedReplicas: 2,
      readyReplicas: 0,
      availableReplicas: 0,
      podsTruncated: false,
      pods: [0, 1].map((index) => ({
        name: `payments-gateway-7d9f8c6b5-${'x'.repeat(20)}${index}`,
        phase: 'Running',
        ready: false,
        currentGeneration: true,
        restartCount: 12,
        reasons: ['CrashLoopBackOff', 'ReadinessProbeFailedWithAVeryLongReasonCode'],
      })),
      events: [
        { reason: 'Unhealthy', count: 48, lastSeenAtUtc: '2026-11-01T09:00:00Z' },
        { reason: 'BackOffRestartingFailedContainer', count: 12, lastSeenAtUtc: null },
      ],
      eventsUnavailableReason: null,
    },
  }

  const states: Record<
    string,
    {
      section: string
      ready: string
      arrange?: (api: FakePoleApi) => void
      /** The state appears only after some time. */
      clock?: boolean
      act?: (page: Page) => Promise<void>
    }
  > = {
    'workload not ready': {
      section: 'logs',
      ready: 'Not ready',
      arrange: (api) => api.json('GET', observationPath, notReady),
      act: (page) => page.getByText('Pods and warnings').first().click(),
    },
    'stale operations': {
      section: 'logs',
      ready: 'Previous operation state is stale.',
      clock: true,
      act: async (page) => {
        await expect(page.getByTestId(/^operation-row-/).filter({ visible: true })).toHaveCount(1)
        await page.route('**/api/v1/resource-deployments/operations?*', (route) =>
          route.abort('failed'),
        )
        // The page updates itself and says when it cannot.
        await page.clock.runFor(61_000)
      },
    },
    'long deployments': {
      section: 'deployments',
      ready: 'Roll back to this',
      arrange: (api) =>
        api.json('GET', `${services}/${service.id}/changes`, {
          items: [
            serviceChange(service, {
              id: 'b'.repeat(24),
              action: 'SourceBuild',
              commit: { sha: 'b'.repeat(40), title: 'Retry-' + 'payment-notifications-'.repeat(8) },
              stoppedAt: 'Build',
              failure: {
                code: 'BuildKitBuildRejected',
                message: 'BuildKit could not pull a required base image. '.repeat(6),
              },
              build: {
                id: 'b'.repeat(24),
                sourceRepositoryId: 'source-1',
                branch: 'release/' + '2026-11-'.repeat(8) + 'hotfix',
                progress: 'Failed',
                phase: 'Building',
                createdAtUtc: '2026-11-01T09:00:00Z',
                startedAtUtc: '2026-11-01T09:00:00Z',
                finishedAtUtc: '2026-11-01T09:01:00Z',
              },
              release: null,
            }),
            serviceChange(service),
            serviceChange(service, {
              id: 'release-3',
              action: 'ImageTagUpdate',
              actor: {
                kind: 'Credential',
                credentialType: 'pole/web-service-deployment-token',
                credentialId: 'token-1',
                name: 'github-actions-'.repeat(5) + 'production',
              },
              release: {
                ...serviceChange(service).release,
                id: 'release-3',
                revision: 3,
                isCurrent: false,
                rollback: 'Available',
                image: {
                  server: 'registry.example.com',
                  name: 'platform/'.repeat(6) + 'payments-gateway',
                  tag: 'release-' + '2026.11.01-'.repeat(8) + 'rc1',
                  digest: null,
                },
              },
            }),
          ],
          nextCursor: null,
          buildsIncluded: true,
        }),
    },
    'failed dependency': {
      section: 'connections',
      ready: 'payments-database-connection-for-the-primary-region',
      arrange: (api) => {
        api.json('GET', '/api/v1/secrets', { items: [secret], nextCursor: null })
        running(api, 'pole/postgresql', { id: 'postgres-payments', name: 'payments' }, group.id, [])
        api.json('GET', `/api/v1/secrets/${secret.id}/usage`, [
          secretUsage(service, 'PAYMENTS_DATABASE_PASSWORD_FOR_THE_PRIMARY_REGION'),
        ])
        api.on('GET', '/api/v1/resource-connections', (request) => ({
          body: pageOf(request, [
            {
              id: 'connection-1',
              name: 'payments-database-connection-for-the-primary-region',
              sourceResourceType: 'pole/web-service',
              sourceResourceId: service.id,
              sourceResourceGroupId: group.id,
              destinationResourceType: 'pole/postgresql',
              destinationResourceId: 'postgres-payments',
              destinationResourceGroupId: group.id,
              endpointId: 'primary',
              status: 'Active',
              generation: 2,
              targets: [
                {
                  phase: 'Apply',
                  status: 'Failed',
                  host: 'postgres-payments.' + 'group-apps-default.'.repeat(3) + 'svc',
                  port: 5432,
                  failureCode: 'NetworkPolicyMissingForTheDestinationNamespace',
                },
              ],
              gitOps: null,
            },
          ]),
        }))
      },
    },
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, state] of Object.entries(states))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        memberOf(api, alpha)
        serviceWorkspace(api, group, [service])
        state.arrange?.(api)
        if (state.clock) await page.clock.install()

        await page.goto(section(state.section))
        await expect(
          page.getByRole('main').getByRole('heading', { name: 'payments-gateway' }).first(),
        ).toBeVisible()
        await state.act?.(page)
        await expect(page.getByRole('main').getByText(state.ready).first()).toBeVisible()

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
          await expectSelectedSectionVisible(page)
        }
      })

  test('pods and warnings open with the mouse and toggle with Enter and Space', async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    serviceWorkspace(api, group, [service])
    // A fresh observation: the shared fixture's fixed checkedAtUtc reads as stale.
    api.json('GET', observationPath, { ...notReady, checkedAtUtc: new Date().toISOString() })

    await page.goto(section('logs'))
    const target = page.getByTestId(`health-target-${placement.deploymentId}`).first()
    await expect(target.getByTestId('readiness-status')).toHaveText('Not ready')
    const warnings = target.locator('details')
    const toggle = target.getByText('Pods and warnings')

    await toggle.click()
    await expect(warnings).toHaveAttribute('open', '')
    await toggle.press('Enter')
    await expect(warnings).toHaveJSProperty('open', false)
    await toggle.press('Space')
    await expect(warnings).toHaveAttribute('open', '')
    await expect(warnings.getByText('Unhealthy', { exact: false }).first()).toBeVisible()
  })
})
