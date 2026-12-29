// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Realtime events and timers re-read data at any moment. A click must work during such a refresh:
// a control that is disabled between mouse down and mouse up loses the click without a trace.
import type { Locator, Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi, HttpMethod } from './support/fakePoleApi'
import {
  availableComputeProfile,
  availableStorageProfile,
  largerComputeProfile,
  deploymentTarget,
  postgresCluster,
  redisService,
  resourceGroup,
  running,
  serviceWorkspace,
  storageProfile,
  webService,
} from './support/resources'
import { ada, alpha, memberOf, noResourceGroups } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const service = webService('svc-checkout', group, { name: 'checkout' })
const postgres = postgresCluster('pg-orders', group, { name: 'orders' })
const redis = redisService('rd-sessions', group, { name: 'sessions' })
const secret = {
  id: 'secret-db',
  tenantId: alpha.id,
  resourceGroupId: group.id,
  isolationScopeId: group.defaultIsolationScopeId,
  name: 'database-credentials',
  purpose: 'Generic',
  keyNames: ['PASSWORD'],
  currentVersion: 1,
  revision: 1,
  lifecycle: 'Active',
  createdAtUtc: '2026-11-01T09:00:00Z',
  updatedAtUtc: '2026-11-01T09:00:00Z',
  missingValueKeys: [],
}
const profiles = '/api/v1/platform/storage/profiles'
const workspace = (view: string, id: string, section: string) => `/${view}/${id}/${section}`

const actions: Record<
  string,
  {
    url: string
    platformAdmin?: boolean
    world: (api: FakePoleApi) => void
    prepare: (page: Page) => Promise<void>
    button: (page: Page) => Locator
    sends: [HttpMethod, string]
  }
> = {
  'deleting a web service': {
    url: workspace('web-services', service.id, 'overview'),
    world: (api) => {
      serviceWorkspace(api, group, [service])
      api.json(
        'DELETE',
        `/api/v1/web-services/${service.name}`,
        { id: service.id, placement: service.placement },
        202,
      )
    },
    prepare: async (page) => {
      await page.getByRole('button', { name: 'More actions' }).click()
      await page.getByRole('menuitem', { name: 'Delete service' }).click()
    },
    button: (page) => page.getByRole('dialog').getByRole('button', { name: 'Delete service' }),
    sends: ['DELETE', `/api/v1/web-services/${service.name}`],
  },
  'deleting a resource group': {
    url: workspace('resource-groups', group.id, 'overview'),
    world: (api) => {
      serviceWorkspace(api, group, [])
      api.on('DELETE', `/api/v1/resource-groups/${group.id}`, () => ({ status: 204 }))
    },
    prepare: async (page) => {
      await page.getByRole('button', { name: 'More actions' }).click()
      await page.getByRole('menuitem', { name: 'Delete group' }).click()
    },
    button: (page) => page.getByRole('dialog').getByRole('button', { name: 'Delete group' }),
    sends: ['DELETE', `/api/v1/resource-groups/${group.id}`],
  },
  'saving a PostgreSQL configuration': {
    url: workspace('postgres', postgres.id, 'configuration'),
    world: (api) => {
      serviceWorkspace(api, group, [])
      api.json('GET', `/api/v1/postgres/${postgres.id}`, postgres)
      running(api, 'pole/postgresql', postgres, group.id, [postgres.placement])
      api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
      api.json('GET', '/api/v1/compute-profiles/available', [
        availableComputeProfile,
        largerComputeProfile,
      ])
      api.json(
        'PUT',
        `/api/v1/postgres/${postgres.name}`,
        { id: postgres.id, placement: postgres.placement },
        202,
      )
    },
    prepare: async (page) => {
      await page.getByLabel('Compute profile').selectOption(largerComputeProfile.id)
      await page.getByLabel('Replication mode').selectOption('SynchronousHa')
      await page.getByLabel('Instances', { exact: true }).fill('3')
      await page.getByLabel('Storage per instance (GiB)').fill('20')
    },
    button: (page) => page.getByRole('button', { name: 'Save changes' }),
    sends: ['PUT', `/api/v1/postgres/${postgres.name}`],
  },
  'saving a Redis configuration': {
    url: workspace('redis', redis.id, 'configuration'),
    world: (api) => {
      serviceWorkspace(api, group, [])
      api.json('GET', `/api/v1/redis-services/${redis.id}`, redis)
      running(api, 'pole/redis', redis, group.id, [redis.placement])
      api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
      api.json('GET', '/api/v1/compute-profiles/available', [
        availableComputeProfile,
        largerComputeProfile,
      ])
      api.json(
        'PUT',
        `/api/v1/redis-services/${redis.name}`,
        { id: redis.id, placement: redis.placement },
        202,
      )
    },
    prepare: async (page) => {
      await page.getByLabel('Compute profile').selectOption(largerComputeProfile.id)
    },
    button: (page) => page.getByRole('button', { name: 'Save and restart' }),
    sends: ['PUT', `/api/v1/redis-services/${redis.name}`],
  },
  'creating a Secret': {
    url: `/secrets/new`,
    world: (api) => {
      serviceWorkspace(api, group, [])
      api.problem('POST', '/api/v1/secrets', 409, { detail: 'The name is taken.' })
    },
    prepare: async (page) => {
      await page.getByLabel('Name', { exact: true }).fill('database-credentials')
      await page.getByRole('textbox', { name: 'Key 1' }).fill('PASSWORD')
      await page.getByLabel('Value 1', { exact: true }).fill('not-a-real-value')
    },
    button: (page) => page.getByRole('button', { name: 'Create secret' }),
    sends: ['POST', '/api/v1/secrets'],
  },
  'binding a Secret': {
    url: workspace('secrets', secret.id, 'used-by'),
    world: (api) => {
      serviceWorkspace(api, group, [service])
      api.json('GET', `/api/v1/secrets/${secret.id}`, secret)
      api.json('GET', `/api/v1/secrets/${secret.id}/usage`, [])
      api.json('GET', `/api/v1/secrets/${secret.id}/projections`, [])
      api.json('GET', '/api/v1/resource-deployments', [service.placement])
      api.json('POST', `/api/v1/secrets/${secret.name}/bindings`, {
        id: secret.id,
        revision: secret.revision + 1,
      })
    },
    prepare: async (page) => {
      await page.getByRole('button', { name: 'Add resource' }).click()
      await page.getByLabel('Resource', { exact: true }).selectOption(`registration-${service.id}`)
    },
    button: (page) => page.getByRole('button', { name: 'Give access' }),
    sends: ['POST', `/api/v1/secrets/${secret.name}/bindings`],
  },
  // This form also needs a current storage inventory, so it waits for the refresh before sending.
  'creating a storage profile': {
    url: '/admin/storage',
    platformAdmin: true,
    world: (api) => {
      noResourceGroups(api)
      api.json('GET', '/api/v1/platform/deployment-targets', [deploymentTarget])
      api.json('GET', profiles, [])
      api.json('POST', profiles, storageProfile, 201)
      api.on('GET', '/api/v1/platform/storage/observation', () => ({
        body: {
          deploymentTargetId: deploymentTarget.id,
          connectionVersion: 1,
          observationVersion: 1,
          checkedAtUtc: new Date().toISOString(),
          complete: true,
          storageClasses: [
            {
              name: 'standard-rwo',
              provisioner: 'pd.csi.storage.gke.io',
              isDefault: true,
              reclaimPolicy: 'Delete',
              volumeBindingMode: 'WaitForFirstConsumer',
              allowVolumeExpansion: true,
            },
          ],
          persistentVolumes: [],
          persistentVolumeClaims: [],
        },
      }))
    },
    prepare: async (page) => {
      await page.getByLabel('Technical name').fill('standard')
      await page.getByLabel('Display name').fill('Standard SSD')
    },
    button: (page) => page.getByRole('button', { name: 'Create profile' }),
    sends: ['POST', profiles],
  },
}

for (const [name, action] of Object.entries(actions))
  test(`${name} works when a refresh starts during the click`, async ({
    page,
    api,
    signIn,
    realtime,
  }) => {
    await signIn(action.platformAdmin ? { ...ada, roles: ['pole-platform-admin'] } : ada)
    await realtime.enable()
    memberOf(api, alpha)
    action.world(api)
    await page.goto(action.url)
    await action.prepare(page)
    const button = action.button(page)
    await expect(button).toBeEnabled()
    // Connecting re-reads covered data once; the click below must meet only its own refresh.
    await expect.poll(() => realtime.subscriptions()).not.toEqual([])
    await page.waitForLoadState('networkidle')

    await button.hover()
    await page.mouse.down()
    const reads = api.holdReads()
    await realtime.reconnect()
    await expect.poll(reads.count).toBeGreaterThan(0)
    await page.mouse.up()
    reads.release()

    await expect.poll(() => api.requestsTo(...action.sends).length).toBe(1)
  })

for (const [name, failing] of [
  ['an empty list', false],
  ['a list that could not be loaded', true],
] as const)
  test(`the create action of ${name} works when a refresh starts during the click`, async ({
    page,
    api,
    signIn,
    realtime,
  }) => {
    await signIn(ada)
    await realtime.enable()
    memberOf(api, alpha)
    serviceWorkspace(api, group, [])
    if (failing) api.problem('GET', '/api/v1/web-services', 503, { detail: 'Unavailable.' })
    await page.goto('/web-services')
    await expect(
      page.getByText(failing ? 'Web services could not be loaded' : 'No web services yet'),
    ).toBeVisible()
    const button = page.getByRole('main').getByRole('link', { name: 'New service' })
    await expect(button).toBeVisible()
    await expect.poll(() => realtime.subscriptions()).not.toEqual([])
    await page.waitForLoadState('networkidle')

    await button.hover()
    await page.mouse.down()
    const reads = api.holdReads()
    await realtime.reconnect()
    await expect.poll(reads.count).toBeGreaterThan(0)
    await page.mouse.up()
    reads.release()

    await expect(page).toHaveURL('/web-services/new')
  })
