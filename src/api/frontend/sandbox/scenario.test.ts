// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment node

import { expect, it, test } from 'vitest'
import { savedSettings, specOf } from '../src/modules/functions/configurationModel'
import { recordRequest } from '../ui-tests/support/fakePoleApi'
import { OpenApiContract } from '../ui-tests/support/openApiContract'
import { sandboxResources } from './resources'
import { scenario } from './scenario'
import {
  formatState,
  formatStateCookie,
  parseState,
  sandboxOptions,
  stateFromCookies,
  type SandboxState,
} from './state'
import { sandboxWrites } from './writes'

const contract = new OpenApiContract()
const defaults = parseState('')

const get = async (state: SandboxState, path: string, tenant?: string) => {
  const request = recordRequest(
    'GET',
    new URL(`/api/v1${path}`, 'http://sandbox.invalid'),
    tenant ? { 'x-pole-tenant-id': tenant } : {},
    null,
  )
  const api = scenario(state, request, contract)
  const answer = await api.answer(request)
  return { answer, problems: api.problems() }
}

const lists = [
  '/resource-groups?pageNumber=1&pageSize=20',
  '/resource-deployments/operations?pageNumber=1&pageSize=20',
  '/web-services?pageNumber=2&pageSize=20',
  '/function-apps?pageNumber=1&pageSize=20',
  '/postgres?pageNumber=1&pageSize=20',
  '/postgres/managed-database-candidates',
  '/redis-services?pageNumber=1&pageSize=20',
  '/seaweedfs?pageNumber=1&pageSize=20',
  '/secrets?pageSize=20',
  '/domain-zones',
  '/gitops/sources?page=1&pageSize=20',
  '/git-provider-connections',
  '/source-repositories',
  '/source-build-configurations',
  '/source-build-jobs?pageNumber=1&pageSize=20',
  '/backups/destinations',
  '/backups/policies',
  '/backups/archives',
  '/backups/operations?pageSize=20',
  '/telemetry/destinations?pageNumber=1&pageSize=20',
  '/tenants/tenant-a/members',
  '/tenants/tenant-a/invitations',
  '/audit-records?pageSize=20',
  '/search?query=o&pageNumber=1&pageSize=20',
]
const details = [
  '/resource-groups/group-apps',
  '/resource-groups/group-apps/resources?pageNumber=1&pageSize=20',
  '/resource-groups/group-apps/isolation-scopes',
  '/resource-groups/group-apps/runtime-cells',
  '/resource-groups/group-apps/connections?pageNumber=1&pageSize=200',
  '/resource-deployments/observations?deploymentId=svc-checkout-deployment&deploymentId=pg-orders-deployment',
  '/function-apps/fn-shop-jobs',
  '/function-apps/fn-shop-jobs/revisions',
  '/function-apps/fn-shop-jobs/invocations?take=200',
  '/function-apps/fn-shop-jobs/invocations?take=200&failedOnly=true',
  '/function-apps/fn-shop-jobs/usage?fromUtc=2026-11-01T09:00:00.000Z',
  '/function-apps/fn-nightly-jobs',
  '/function-apps/shop-jobs/deletion',
  '/function-apps/webhooks/deletion',
  '/resource-deployments/?resourceType=pole/function-app&resourceId=fn-shop-jobs',
  '/web-services/svc-checkout',
  '/web-services/checkout/deletion',
  '/web-services/svc-checkout/changes',
  '/web-services/svc-checkout/changes/current',
  '/web-services/svc-checkout/changes/build-failed',
  '/web-services/svc-payments/changes',
  '/web-services/svc-payments/changes/svc-payments-release-1',
  '/web-services/svc-checkout/hostnames',
  '/resource-deployments/operations?resourceType=pole/web-service&resourceId=svc-checkout',
  '/resource-deployments/svc-checkout-deployment/observation',
  '/resource-deployments/svc-checkout-deployment/diagnostics',
  '/resource-connections?pageNumber=1&pageSize=20&sourceResourceType=pole/web-service&sourceResourceId=svc-checkout',
  '/resource-connections?pageNumber=1&pageSize=100&sourceResourceType=pole/function-app&sourceResourceId=fn-shop-jobs',
  '/resource-connections/endpoints?resourceType=pole/postgresql&resourceId=pg-orders',
  '/secret-bindings?consumerType=pole/function-app&consumerId=fn-shop-jobs',
  '/postgres/pg-orders',
  '/redis-services/rd-sessions',
  '/redis-services/sessions-cache/deletion',
  '/seaweedfs/sw-media',
  '/seaweedfs/sw-media/buckets',
  '/seaweedfs/media-store/deletion',
  '/secrets/secret-db',
  '/secrets/secret-db/usage',
  '/secrets/secret-db/projections',
  '/domain-zones/zone-1/bindings?pageNumber=1&pageSize=20',
  '/telemetry/destinations/otlp-main',
  '/telemetry/destinations/otlp-main/users?pageNumber=1&pageSize=20',
  '/telemetry/destinations/otlp-shared/users?pageNumber=1&pageSize=20',
  '/telemetry/bindings?resourceType=pole/web-service&resourceId=svc-checkout',
  '/telemetry/bindings?resourceType=pole/postgresql&resourceId=pg-orders',
  '/telemetry/bindings?resourceType=pole/redis&resourceId=rd-sessions',
  '/telemetry/bindings?resourceType=pole/seaweedfs&resourceId=sw-documents',
  '/telemetry/group-defaults/group-apps',
  '/telemetry/group-defaults/group-apps/services',
  '/gitops/sources/source-platform/resources?page=1&pageSize=20',
  '/gitops/sources/source-platform/runs?page=1&pageSize=20',
  '/gitops/sources/source-platform/previews?page=1&pageSize=20',
  '/source-build-jobs/build-failed/logs?webServiceId=svc-checkout&afterSequence=0',
  '/audit-records/resource?resourceType=pole/redis&resourceId=rd-sessions',
]
const platform = [
  '/platform/deployment-targets',
  '/platform/compute-profiles?pageNumber=1&pageSize=20',
  '/platform/compute-profiles/medium',
  '/platform/compute-profiles/medium/usage',
  '/platform/storage/profiles',
  '/platform/storage/profiles/standard/usage',
  '/platform/storage/storage-classes?deploymentTargetId=target-1',
  '/platform/storage/observation?deploymentTargetId=target-1',
  '/platform/audit-records?pageSize=20',
]

for (const content of sandboxOptions.content)
  for (const deployments of sandboxOptions.deployments)
    it(`answers as the server could with ${content} content and ${deployments} deployments`, async () => {
      const state = { ...defaults, content, deployments }
      for (const path of [...lists, ...details])
        expect(await get(state, path, 'tenant-a'), path).toMatchObject({
          answer: { status: 200 },
          problems: [],
        })
      for (const path of platform)
        expect(await get({ ...state, user: 'administrator' }, path), path).toMatchObject({
          answer: { status: 200 },
          problems: [],
        })
    })

it.each(sandboxOptions.requirements)(
  'answers the choices of create forms as the server could: %s',
  async (requirements) => {
    const state = { ...defaults, requirements }
    const items = async (path: string) => {
      const { answer, problems } = await get(state, path, 'tenant-a')
      expect(problems, path).toEqual([])
      return (JSON.parse(answer.body) as { id: string }[]).map(({ id }) => id)
    }
    const cluster = await get(state, '/cluster', 'tenant-a')
    expect(cluster.problems).toEqual([])
    expect(JSON.parse(cluster.answer.body)).toMatchObject({
      acceptsWorkloads: ['complete', 'no-profile'].includes(requirements),
    })
    const administrator = { ...state, user: 'administrator' } as const
    const clusters = await get(administrator, '/platform/deployment-targets')
    expect(clusters.problems).toEqual([])
    expect(JSON.parse(clusters.answer.body)).toHaveLength(requirements === 'no-cluster' ? 0 : 1)
    const profiles = await items('/storage-profiles?resourceType=pole/redis')
    expect(profiles).toHaveLength(requirements === 'no-profile' ? 0 : 1)
  },
)

it('answers every write as the server could', () => {
  for (const [method, path, status, body] of sandboxWrites(sandboxResources(defaults))) {
    const concrete = `/api/v1${path.replaceAll('*', 'x')}`
    const name = `${method} ${path}`
    expect(contract.operation(method, concrete), name).toBeDefined()
    const request = recordRequest(method, new URL(concrete, 'http://sandbox.invalid'), {}, null)
    expect(contract.checkResponse(method, concrete, status, body?.(request)), name).toEqual([])
  }
})

it('starts a release for equal settings of a function only after a failed one', () => {
  const resources = sandboxResources(defaults)
  const [, , , answer] = sandboxWrites(resources).find(
    ([method, path]) => method === 'PUT' && path === '/function-apps/*',
  )!
  const started = (name: string, changed = {}) => {
    const { app, releases } = resources.functions.find((item) => item.name === name)!
    const spec = specOf(savedSettings(releases[0].spec), changed, releases[0].spec.image)
    const url = new URL(`/api/v1/function-apps/${name}`, 'http://sandbox.invalid')
    const request = { ...recordRequest('PUT', url, {}, null), body: { spec, tags: [] } }
    return (answer!(request) as { revisionNumber: number }).revisionNumber - app.revision
  }
  expect(started('shop-jobs')).toBe(0)
  expect(started('shop-jobs', { maxInstances: { from: '5', to: '9' } })).toBe(1)
  expect(started('webhooks')).toBe(1)
})

test('the second tenant is empty and does not know the resources of the first', async () => {
  const list = await get(defaults, '/postgres?pageNumber=1&pageSize=20', 'tenant-b')
  expect(JSON.parse(list.answer.body)).toMatchObject({ items: [], totalCount: 0 })
  expect((await get(defaults, '/postgres/pg-orders', 'tenant-b')).answer.status).toBe(404)
})

test('member lists follow the tenant in the path, because their requests send no tenant header', async () => {
  const roles = async (tenant: string) => {
    const { answer, problems } = await get(defaults, `/tenants/${tenant}/members`)
    expect(problems).toEqual([])
    const members = JSON.parse(answer.body) as { userId: string; role: string }[]
    return Object.fromEntries(members.map(({ userId, role }) => [userId, role]))
  }
  expect(await roles('tenant-a')).toMatchObject({ 'user-ada': 'Owner', 'user-vera': 'Viewer' })
  expect(await roles('tenant-b')).toMatchObject({ 'user-ada': 'Viewer' })
})

test('only the platform administrator reads the platform, and has no tenant', async () => {
  expect((await get(defaults, platform[0])).answer.status).toBe(403)
  const tenants = await get({ ...defaults, user: 'administrator' }, '/tenants')
  expect(JSON.parse(tenants.answer.body)).toEqual([])
})

test('a failing API still answers the reads that open the console', async () => {
  const state = { ...defaults, api: 'failing' as const }
  expect((await get(state, '/tenants')).answer.status).toBe(200)
  expect((await get(state, '/tenants/tenant-a/access')).answer.status).toBe(200)
  expect((await get(state, '/tenants/tenant-a/members', 'tenant-a')).answer.status).toBe(503)
})

test('the state survives its cookie, and unknown values fall back to the defaults', () => {
  const state: SandboxState = {
    content: 'many',
    user: 'viewer',
    deployments: 'failed',
    requirements: 'no-profile',
    api: 'slow',
  }
  const [cookie] = formatStateCookie(state).split(';')
  expect(stateFromCookies(`other=1; ${cookie}`)).toEqual(state)
  expect(parseState(formatState(state))).toEqual(state)
  expect(stateFromCookies('')).toEqual(defaults)
  expect(parseState('user=root&content=empty')).toEqual({ ...defaults, content: 'empty' })
})
