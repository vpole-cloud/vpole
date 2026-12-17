// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { Tenant } from '../src/types'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import {
  desktop,
  expectFitsViewport,
  expectSelectedSectionVisible,
  expectReadableText,
  mobile,
  useTheme,
} from './support/layout'
import {
  resourceGroup,
  running,
  serviceRelease,
  serviceWorkspace,
  webService,
} from './support/resources'
import { ada, alpha, beta, memberOf, page as pageOf } from './support/world'

const services = '/api/v1/web-services'
const groups = '/api/v1/resource-groups'
const applications = resourceGroup('group-apps', { name: 'Applications', resourceCount: 1 })
const checkout = webService('svc-checkout', applications, { name: 'checkout' })
const catalog = '/?view=web-services'

const inventory = (
  api: FakePoleApi,
  items: ReturnType<typeof webService>[],
  totalCount = items.length,
) => api.on('GET', services, (request) => ({ body: { ...pageOf(request, items), totalCount } }))

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  api.on('GET', groups, (request) => ({ body: pageOf(request, [applications]) }))
})

test('the inventory lists each service with its group and image', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])

  await page.goto(catalog)

  const row = page.getByTestId(`resource-row-${checkout.id}`)
  await expect(row.getByRole('link', { name: 'checkout' })).toBeVisible()
  await expect(row).toContainText('Applications')
  await expect(row).toContainText('library/nginx')
  await expect(page.getByText('1 service', { exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: 'New service' })).toBeEnabled()
})

test('a viewer cannot create or delete services', async ({ page, api }) => {
  memberOf(api, { ...beta, isDefault: true })
  inventory(api, [checkout])

  await page.goto(catalog)

  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect(page.getByRole('button', { name: 'New service' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Delete checkout' })).toBeDisabled()
})

test('an empty tenant is invited to create its first service', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [])

  await page.goto(catalog)

  await expect(page.getByText('No web services yet.')).toBeVisible()
  await expect(page.getByText('Create your first service using a container image.')).toBeVisible()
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

  await expect(page.getByText('No matching services.')).toBeVisible()
  const searched = api.requestsTo('GET', services).at(-1)!
  expect(searched.query.get('search')).toBe('billing')
  expect(searched.query.get('pageNumber')).toBe('1')
})

test('a failed inventory can be retried', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.problem('GET', services, 503, { detail: 'Inventory is unavailable.' }, 1)

  await page.goto(catalog)
  await expect(page.getByText('Unable to load web services.')).toBeVisible()
  await page.getByRole('button', { name: 'Retry inventory' }).click()

  await expect(page.getByTestId(`resource-row-${checkout.id}`)).toBeVisible()
  await expect(page.getByText('Unable to load web services.')).toHaveCount(0)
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
  inventory(api, [checkout])
  api.json('DELETE', `${services}/${checkout.id}`, { id: checkout.id, deployments: [] }, 202)

  await page.goto(catalog)
  await page.getByRole('button', { name: 'Delete checkout' }).click()
  inventory(api, [])
  await page
    .getByRole('dialog', { name: 'Delete checkout?' })
    .getByRole('button', { name: 'Delete service' })
    .click()

  await expect(page.getByText('No web services yet.')).toBeVisible()
  expect(api.requestsTo('DELETE', `${services}/${checkout.id}`)).toHaveLength(1)
})

test('a failed deletion keeps the dialog open with the reason', async ({ page, api }) => {
  memberOf(api, alpha)
  inventory(api, [checkout])
  api.problem('DELETE', `${services}/${checkout.id}`, 409, {
    detail: 'The service has active deployments.',
  })

  await page.goto(catalog)
  await page.getByRole('button', { name: 'Delete checkout' }).click()
  const dialog = page.getByRole('dialog', { name: 'Delete checkout?' })
  await dialog.getByRole('button', { name: 'Delete service' }).click()

  await expect(dialog.getByText('Deletion failed.')).toBeVisible()
  await expect(dialog.getByText('The service has active deployments.')).toBeVisible()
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
  const resource = (section: string) => `?resource=${long.id}&tenant=${alpha.id}&section=${section}`
  const groupResource = (section: string) =>
    `/?view=resource-groups&resource=${group.id}&tenant=${alpha.id}&section=${section}`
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
        await expect(page).toHaveURL(/resource=catalog/)
        await page.getByRole('button', { name: 'New service' }).click()
      },
    },
    'new group': {
      url: '/?view=resource-groups',
      heading: 'New resource group',
      open: async (page) => {
        await expect(page.getByRole('main').getByText(group.name).first()).toBeVisible()
        await page.getByRole('button', { name: 'New group' }).click()
      },
    },
    overview: {
      url: catalog + resource('overview').replace('?', '&'),
      heading: 'Service overview',
    },
    deployments: {
      url: catalog + resource('deployments').replace('?', '&'),
      heading: 'Physical deployments',
    },
    configuration: {
      url: catalog + resource('configuration').replace('?', '&'),
      heading: 'Service configuration',
    },
    builds: { url: catalog + resource('builds').replace('?', '&'), heading: 'Source builds' },
    dependencies: {
      url: catalog + resource('dependencies').replace('?', '&'),
      heading: 'Application dependencies',
    },
    domains: {
      url: catalog + resource('domains').replace('?', '&'),
      heading: 'Domains and hostnames',
    },
    releases: { url: catalog + resource('releases').replace('?', '&'), heading: 'Releases' },
    operations: {
      url: catalog + resource('operations').replace('?', '&'),
      heading: 'Operations and health',
    },
    activity: { url: catalog + resource('activity').replace('?', '&'), heading: 'Activity' },
    'activity as a viewer': {
      url: catalog + resource('activity').replace('?', '&'),
      heading: 'Activity',
      member: { ...alpha, role: 'Viewer' },
    },
    'group operations': { url: groupResource('operations'), heading: 'Operations and health' },
    'overview as a viewer': {
      url: catalog + resource('overview').replace('?', '&'),
      heading: 'Service overview',
      member: { ...alpha, role: 'Viewer' },
    },
    'operations as a viewer': {
      url: catalog + resource('operations').replace('?', '&'),
      heading: 'Operations and health',
      member: { ...alpha, role: 'Viewer' },
    },
    groups: { url: '/?view=resource-groups', heading: 'Environment boundaries' },
    'group resources': { url: groupResource('resources'), heading: 'Group resources' },
    'group configuration': { url: groupResource('configuration'), heading: 'Edit resource group' },
    'group activity': { url: groupResource('activity'), heading: 'Activity' },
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
          if (screen.url.includes('section=')) await expectSelectedSectionVisible(page)
        }
      })
})

test.describe('web service operation, release and dependency states fit desktop and phone', () => {
  const group = resourceGroup('group-apps', { name: 'Applications', resourceCount: 1 })
  const secret = {
    id: 'secret-db',
    tenantId: alpha.id,
    resourceGroupId: group.id,
    isolationScopeId: group.defaultIsolationScopeId,
    name: 'payments-database-credentials-for-the-europe-west-cluster',
    purpose: 'Generic',
    keyNames: ['DATABASE_PASSWORD'],
    currentVersion: 1,
    revision: 1,
    lifecycle: 'Active',
    createdAtUtc: '2026-11-01T09:00:00Z',
    updatedAtUtc: '2026-11-01T09:00:00Z',
    missingValueKeys: [],
  }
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
  const [placement] = service.deployments
  const section = (name: string) =>
    `${catalog}&resource=${service.id}&tenant=${alpha.id}&section=${name}`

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
      act?: (page: Page) => Promise<void>
    }
  > = {
    'workload not ready': {
      section: 'operations',
      ready: 'Not ready',
      arrange: (api) => api.json('GET', observationPath, notReady),
      act: (page) => page.getByText('Pods and warnings').first().click(),
    },
    'stale operations': {
      section: 'operations',
      ready: 'Previous operation state is stale.',
      act: async (page) => {
        await expect(page.getByTestId(/^operation-row-/).filter({ visible: true })).toHaveCount(1)
        await page.route('**/api/v1/resource-deployments/operations?*', (route) =>
          route.abort('failed'),
        )
        await page.getByRole('button', { name: 'Refresh operations' }).click()
      },
    },
    'release history': {
      section: 'releases',
      ready: 'Revision 4 · Rollback',
      arrange: (api) =>
        api.on('GET', `/api/v1/web-services/${service.id}/releases`, (request) => ({
          body: {
            activeRevision: 4,
            releases: pageOf(request, [
              serviceRelease(service, {
                id: 'release-4',
                resourceRevision: 4,
                action: 'Rollback',
                outcome: 'Pending',
                completedAtUtc: null,
              }),
              serviceRelease(service, {
                id: 'release-3',
                resourceRevision: 3,
                action: 'Redeploy',
                outcome: 'Failed',
                failureMessage:
                  'The deployment target rejected the workload because its image pull secret is missing. '.repeat(
                    2,
                  ),
              }),
              serviceRelease(service, { id: 'release-1', resourceRevision: 1 }),
            ]),
          },
        })),
    },
    'failed dependency': {
      section: 'dependencies',
      ready: 'payments-database-connection-for-the-primary-region',
      arrange: (api) => {
        api.json('GET', '/api/v1/secrets', { items: [secret], nextCursor: null })
        running(api, 'pole/postgresql', { id: 'postgres-payments', name: 'payments' }, group.id, [])
        api.json('GET', `/api/v1/secrets/${secret.id}/usage`, [
          {
            binding: {
              id: 'binding-1',
              consumerType: 'pole/web-service',
              consumerId: service.id,
              usage: 'Environment',
              allDeployments: true,
              deploymentIds: [],
              keyMappings: {
                DATABASE_PASSWORD: 'PAYMENTS_DATABASE_PASSWORD_FOR_THE_PRIMARY_REGION',
              },
            },
            affectedDeploymentIds: [placement.deploymentId],
          },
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
                  targetId: 'target-1',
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

    await page.goto(section('operations'))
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
