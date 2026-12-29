// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { Tenant } from '../src/types'
import { connectionsOf, network } from './support/connections'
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
import { resourceGroup, serviceChange, serviceWorkspace, webService } from './support/resources'
import { tenantSecret } from './support/secrets'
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
    `${services}/${checkout.name}`,
    { id: checkout.id, placement: checkout.placement },
    202,
  )

  api.json('GET', `${services}/${checkout.name}/deletion`, {
    confirmation: 'seen',
    visible: [],
    hiddenCount: 2,
  })

  await page.goto(`${catalog}/${checkout.id}`)
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete service' }).click()
  await expect(page.getByRole('dialog')).toContainText('This also removes 2 connections')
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
  const deletions = api.requestsTo('DELETE', `${services}/${checkout.name}`)
  expect(deletions).toHaveLength(1)
  expect(deletions[0].headers['if-match']).toBe(
    `"${checkout.id}.${checkout.configurationRevision}"`,
  )
  expect(deletions[0].query.get('confirmedConnections')).toBe('seen')
})

test('a failed deletion keeps the dialog open with the reason', async ({ page, api }) => {
  memberOf(api, alpha)
  serviceWorkspace(api, applications, [checkout])
  api.problem('DELETE', `${services}/${checkout.name}`, 409, {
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
      heading: 'New web service',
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
      heading: 'Size',
    },
    connections: {
      url: resource('connections'),
      heading: 'Connections',
    },
    logs: {
      url: resource('logs'),
      heading: long.name,
      open: (page) => expect(page.getByRole('log')).toContainText('Listening on port 80'),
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
      heading: long.name,
      open: (page) => expect(page.getByRole('log')).toContainText('Listening on port 80'),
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
            secret: secret.name,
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
      section: 'overview',
      ready: 'Warning: ',
      arrange: (api) =>
        api.on('GET', observationPath, () => ({
          body: { ...notReady, checkedAtUtc: new Date().toISOString() },
        })),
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
    'failed connection': {
      section: 'connections',
      ready: 'NetworkPolicyMissingForTheDestinationNamespace',
      arrange: (api) => {
        const to = { id: 'postgres-payments', name: 'payments-database-of-the-primary-region' }
        connectionsOf(api, group, service, {
          networks: [
            network(
              'network-payments',
              service,
              { ...to, group: group.id },
              {
                targets: [
                  {
                    phase: 'Apply',
                    status: 'Failed',
                    host: 'postgres-payments.' + 'group-apps-default.'.repeat(3) + 'svc',
                    port: 5432,
                    failureCode: 'NetworkPolicyMissingForTheDestinationNamespace',
                  },
                ],
              },
            ),
          ],
          secrets: [secret],
          bound: [secret.id],
        })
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
})
