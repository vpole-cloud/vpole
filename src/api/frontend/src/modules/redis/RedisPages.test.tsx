// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster } from '../../test/cluster'
import { act, useLayoutEffect, type ComponentType } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { requiredLabels } from '../../test/requiredLabels'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { withoutTelemetry } from '../../test/telemetryFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { useQuerySession, type QuerySession } from '../../data/querySession'
import type { RedisService } from '../../types'
import type { ResourceDeletionConnections } from '../../data/resourceDeletion'
import { guideModule } from '../guide/GuideModule'
import { redisModule } from './RedisModule'
import { overviewModule } from '../platform/PlatformModules'
import { NewRedisPage } from './NewRedisPage'
import { RedisListPage } from './RedisListPage'
import { RedisPage } from './RedisPage'
import { isResourceName, resourceNamePattern } from '../../data/resourceName'
import { OverviewView } from '../platform/PlatformViews'

let querySession: QuerySession
/** The page itself instead of its lazy import, reporting the query session it renders in. */
function observed<Props extends object>(Page: ComponentType<Props>) {
  return function ObservedPage(props: Props) {
    const session = useQuerySession()
    useLayoutEffect(() => {
      querySession = session
    }, [session])
    return <Page {...props} />
  }
}
const registry = createAppRegistry([
  guideModule,
  {
    ...redisModule,
    views: redisModule.views.map((view) => ({
      ...view,
      component: observed(RedisListPage),
      pages: {
        new: observed(NewRedisPage),
        resource: { ...view.pages!.resource, component: observed(RedisPage) },
      },
    })),
  },
  {
    ...overviewModule,
    views: overviewModule.views.map((view) => ({ ...view, component: OverviewView })),
  },
])
const initial: RedisService = {
  id: 'database',
  name: 'orders',
  resourceGroupId: 'group',
  revision: 1,
  lifecycle: 'Active',
  tags: ['cache'],
  spec: { storage: { sizeGb: 1, storageProfileId: 'disk' } },
  placement: {
    deploymentId: 'deployment',
    isolationScopeId: 'scope',
    runtimeCellId: 'cell',
    desiredGeneration: 1,
    observedGeneration: 1,
    status: 'Applied',
    fixedReplicas: 1,
    resourceRevision: 1,
    deploymentRevision: 1,
    desiredOperation: 'Apply',
    failedAttempts: 0,
    retryable: false,
    retryNotBeforeUtc: null,
    compute: {
      displayName: 'Small',
      profile: { computeProfileId: 'small' },
      requests: { cpuMillis: 100, memoryMi: 128 },
      limits: { cpuMillis: 200, memoryMi: 256 },
      extendedResources: [],
    },
    endpoints: [{ kind: 'Redis', host: 'orders.internal', port: 6379, scheme: 'redis' }],
  },
}
const kept = {
  lifecycle: 'Deleting',
  deletionRequestedAtUtc: '2026-01-01T00:00:00Z',
  deletionDeadlineUtc: '2099-01-01T00:00:00Z',
} as const
const small = {
  requests: { cpuMillis: 100, memoryMi: 128 },
  limits: { cpuMillis: 200, memoryMi: 256 },
}
const tiny = {
  requests: { cpuMillis: 50, memoryMi: 64 },
  limits: { cpuMillis: 100, memoryMi: 128 },
}
let offered: typeof tiny
let root: Root
let container: HTMLDivElement
let redis: RedisService
let deletion: ResourceDeletionConnections
let deletionRefusal: { status: number; code: string; title: string } | undefined
/** What the server answers to a restore or an erasure. */
let endRetention: (operation: string) => Promise<Response>
let creationRefusal: Record<string, unknown> | undefined
let failUpdate: boolean
let failList: boolean
let pendingDetails: Promise<Response> | undefined
const requests = strictFetch()
const fetchMock = requests.fetch
const json = (value: unknown) => Promise.resolve(new Response(JSON.stringify(value)))
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = true
      },
    },
    close: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = false
      },
    },
  })
  vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => {
    callback(0)
    return 1
  })
  localStorage.clear()
  window.history.replaceState({}, '', '/redis')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  redis = structuredClone(initial)
  deletion = { confirmation: null, visible: [], hiddenCount: 0 }
  deletionRefusal = undefined
  endRetention = (operation) => {
    redis =
      operation === 'restore'
        ? { ...structuredClone(initial), revision: redis.revision + 1 }
        : { ...redis, revision: redis.revision + 1, deletionDeadlineUtc: new Date().toISOString() }
    return json({
      id: redis.id,
      placement: redis.placement,
      ...(operation === 'restore' && { lostConnections: { visible: [], hiddenCount: 0 } }),
    })
  }
  creationRefusal = undefined
  offered = tiny
  failUpdate = false
  failList = false
  pendingDetails = undefined
  requests.reset()
  fetchMock.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    // Whoever acted in the activity is named after the members of the tenant.
    if (url.pathname.endsWith('/members')) return json([])
    if (url.pathname.endsWith('/audit-records/resource'))
      return json({
        items: [
          {
            id: 'audit-1',
            actionId: 'pole/redis.updated',
            occurredAtUtc: '2026-01-01T00:00:00Z',
            actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
            subjects: [
              {
                type: 'pole/redis',
                id: url.searchParams.get('resourceId'),
                name: 'subject',
                resourceGroupId: 'group',
              },
            ],
            changes: [{ field: 'storage.sizeGb', values: { before: '5', after: '10' } }],
            visibility: 'ResourceReaders',
          },
        ],
        nextCursor: null,
        retentionDays: 365,
      })
    if (url.pathname.endsWith('/redis-services/')) {
      if (init?.method === 'POST')
        return creationRefusal
          ? Promise.resolve(new Response(JSON.stringify(creationRefusal), { status: 422 }))
          : json({ redisId: redis.id, placement: redis.placement })
      if (failList) return Promise.resolve(new Response('Catalog unavailable', { status: 503 }))
      return json({
        items: [redis],
        totalCount: 20,
        pageNumber: Number(url.searchParams.get('pageNumber')),
        pageSize: Number(url.searchParams.get('pageSize')),
      })
    }
    if (url.pathname.endsWith('/redis-services/orders') && init?.method === 'PUT') {
      const expected = new Headers(init.headers).get('If-Match')
      if (expected !== `"${redis.id}.${redis.revision}"`)
        return Promise.resolve(
          new Response(
            JSON.stringify({
              title: 'Redis service changed after you read it',
              code: 'redis-services.revision-changed',
            }),
            { status: 412 },
          ),
        )
      if (failUpdate)
        return Promise.resolve(
          new Response(
            JSON.stringify({
              title: 'Validation failed',
              errors: { Tags: ['Tags must not be blank.'] },
            }),
            { status: 400 },
          ),
        )
      const { tags, placement } = JSON.parse(init.body as string)
      redis = { ...redis, tags, revision: redis.revision + 1 }
      if (placement)
        redis.placement = {
          ...redis.placement!,
          compute: {
            ...redis.placement!.compute,
            displayName: 'Tiny',
            profile: { computeProfileId: 'tiny' },
            ...offered,
          },
        }
      return json({ id: redis.id, placement: redis.placement })
    }
    if (url.pathname.endsWith('/redis-services/orders/deletion')) return json(deletion)
    if (url.pathname.endsWith('/redis-services/orders') && init?.method === 'DELETE') {
      if (deletionRefusal)
        return Promise.resolve(
          new Response(JSON.stringify(deletionRefusal), { status: deletionRefusal.status }),
        )
      redis = { ...redis, ...kept, revision: redis.revision + 1 }
      return json({ id: redis.id, placement: redis.placement })
    }
    const operation = /\/redis-services\/orders\/(restore|erase)$/.exec(url.pathname)?.[1]
    if (operation && init?.method === 'POST') return endRetention(operation)
    if (url.pathname.endsWith('/redis-services/database')) return pendingDetails ?? json(redis)
    if (url.pathname.endsWith('/resource-deployments/operations'))
      return json({
        items: [],
        totalCount: 0,
        pageNumber: 1,
        pageSize: 10,
        checkedAtUtc: new Date().toISOString(),
        counts: { waiting: 0, accepted: 0, running: 0, applied: 0, retrying: 0, failed: 0 },
      })
    if (url.pathname.endsWith('/retry')) return json({})
    if (url.pathname.endsWith('/web-services'))
      return json({ items: [], totalCount: 0, pageNumber: 1, pageSize: 8 })
    if (url.pathname.endsWith('/resource-groups'))
      return json({
        items: [{ id: 'group', name: 'Applications', tags: [], description: '', resourceCount: 1 }],
        totalCount: 1,
        pageNumber: 1,
        pageSize: 8,
      })
    if (url.pathname.endsWith('/resource-groups/group'))
      return json({
        id: 'group',
        name: 'Applications',
        tags: [],
        description: '',
        resourceCount: 1,
      })
    if (url.pathname.endsWith('/isolation-scopes'))
      return json([
        {
          id: 'scope',
          resourceGroupId: 'group',
          name: 'Production',
          isDefault: true,
          lifecycle: 'active',
        },
      ])
    if (url.pathname.endsWith('/cluster')) return json(openCluster)
    if (url.pathname.endsWith('/compute-profiles/available'))
      return json([
        {
          id: 'small',
          technicalName: 'small-name',
          displayName: 'Small',
          isDefault: true,
          resources: small,
        },
        {
          id: 'tiny',
          technicalName: 'tiny-name',
          displayName: 'Tiny',
          isDefault: false,
          resources: offered,
        },
      ])
    if (url.pathname.endsWith('/storage-profiles'))
      return json([
        {
          id: 'disk',
          technicalName: 'disk-name',
          displayName: 'Standard disk',
          isDefault: true,
        },
      ])
    if (url.pathname.endsWith('/resource-deployments/operations'))
      return json({
        items: [],
        totalCount: 0,
        pageNumber: 1,
        pageSize: 10,
        checkedAtUtc: new Date().toISOString(),
        counts: { waiting: 0, accepted: 0, running: 0, applied: 0, retrying: 0, failed: 0 },
      })
    if (url.pathname.endsWith('/observation'))
      return json({
        deploymentRevision: redis.placement?.deploymentRevision,
        desiredGeneration: redis.placement?.desiredGeneration,
        checkedAtUtc: new Date().toISOString(),
        observation: { kind: 'Unavailable', reason: 'Unsupported' },
      })
    if (url.pathname.endsWith('/resource-connections/endpoints'))
      return json({
        availability: 'Supported',
        endpoints: [],
        topology: { status: 'NotEvaluated', reasons: [] },
      })
    if (url.pathname.endsWith('/postgres/'))
      return json({ items: [], totalCount: 0, pageNumber: 1, pageSize: 8 })
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(withoutTelemetry(fetchMock)))
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
})
async function render(role: 'Owner' | 'Viewer' = 'Owner', tenantId = 'alpha', token = 'token') {
  const tenant = { id: tenantId, name: tenantId, role, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'http://localhost', token }}
        auth={{
          userId: 'user',
          isPlatformAdmin: false,
          logout: () => {},
        }}
        tenants={{
          items: [tenant],
          activeTenant: tenant,
          activeTenantId: tenant.id,
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
}
const visible = (element: Element) => !element.closest('[hidden]')
const text = () =>
  [...container.querySelectorAll('#app-content *')]
    .filter(visible)
    .map((element) => element.textContent)
    .join(' ')
async function click(name: string) {
  await act(async () => {
    const scope = container.querySelector('dialog[open]') ?? container
    const element = [...scope.querySelectorAll<HTMLElement>('button,a')].find(
      (element) =>
        visible(element) &&
        (element.textContent === name || element.getAttribute('aria-label') === name),
    )
    if (!element) throw new Error(`Missing button ${name}`)
    element.click()
  })
}
async function section(name: string) {
  await act(async () =>
    [...container.querySelectorAll<HTMLAnchorElement>('nav[aria-label="orders sections"] a')]
      .find((element) => element.textContent!.replace(' ●, unsaved changes', '') === name)!
      .click(),
  )
}
function field(name: string) {
  return [...container.querySelectorAll('label')]
    .find((label) => visible(label) && label.querySelector('.field__label')?.textContent === name)!
    .querySelector<HTMLInputElement | HTMLSelectElement>('input,select')!
}
async function fill(name: string, value: string) {
  await act(async () => {
    const input = field(name)
    Object.getOwnPropertyDescriptor(
      input instanceof HTMLSelectElement ? HTMLSelectElement.prototype : HTMLInputElement.prototype,
      'value',
    )!.set!.call(input, value)
    input.dispatchEvent(
      new Event(input instanceof HTMLSelectElement ? 'change' : 'input', { bubbles: true }),
    )
  })
}
/** What a realtime hint or the reread of every minute does. */
const reread = () =>
  act(async () => {
    await querySession.client.refetchQueries({ type: 'active' })
  })
const submit = (name: string) =>
  act(async () =>
    field(name)
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
/** The menu item, or nothing when the menu does not offer it. */
async function chooseDeletion() {
  await act(async () =>
    [...container.querySelectorAll('button')]
      .find((element) => element.textContent!.trim() === 'More actions')!
      .click(),
  )
  await act(async () =>
    [...document.querySelectorAll<HTMLElement>('[role=menuitem]')]
      .find((element) => element.textContent === 'Delete Redis')!
      .click(),
  )
}
const saves = () =>
  fetchMock.mock.calls
    .filter(([, init]) => init?.method === 'PUT')
    .map(([, init]) => JSON.parse(init!.body as string))
async function open() {
  await render()
  await click('orders')
}

it('shows where its telemetry goes and lets the reader choose, with one read of the group', async () => {
  await open()
  expect(text()).toContain(
    'This service has no choice of its own, and Applications has no default.',
  )
  const reads = fetchMock.mock.calls.filter(([url]) =>
    String(url).endsWith('/resource-groups/group'),
  )
  expect(reads).toHaveLength(1)
  await click('Choose a destination')
  expect(window.location.pathname).toBe('/redis/database/telemetry')
  expect(text()).toContain('Where to send telemetry')
})

it('shows the Redis service activity from its resource history', async () => {
  await open()
  await section('Activity')
  const request = fetchMock.mock.calls
    .map(([url]) => new URL(String(url), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/audit-records/resource'))
    .at(-1)
  expect(text()).toContain('ada changed the storage from 5 to 10 GiB')
  expect(request?.searchParams.get('resourceType')).toBe('pole/redis')
  expect(request?.searchParams.get('resourceId')).toBe(redis.id)
})

it('includes its registered catalog in the generic overview', async () => {
  await render()
  await click('Overview')
  expect(
    container.querySelector('section[aria-label="Resource catalogs"] a')?.getAttribute('href'),
  ).toBe('/redis')
})

it('creates the backend Redis shape with the default profiles and normalized tags', async () => {
  await render()
  await click('New Redis')
  expect(requiredLabels(container)).toEqual([
    'Name',
    'Resource group',
    'Storage (GiB)',
    'Compute profile',
  ])
  expect(text()).toContain('Defaults: Production scope, Standard disk, no tags.')
  await act(async () => container.querySelector('summary')!.click())
  await fill('Name', 'new-cache')
  await fill('Tags', ' cache, cache, app ')
  await submit('Name')
  const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')!
  expect(JSON.parse(post[1]!.body as string)).toEqual({
    name: 'new-cache',
    resourceGroup: 'Applications',
    placement: {
      isolationScope: 'Production',
      computeProfile: 'small-name',
    },
    storage: { sizeGb: 1, profile: 'disk-name' },
    tags: ['cache', 'app'],
  })
  expect(window.location.pathname).toBe('/redis/database')
  for (const call of fetchMock.mock.calls.filter(([url]) =>
    /compute-profiles|storage-profiles/.test(String(url)),
  )) {
    expect(new URL(String(call[0])).searchParams.get('resourceType')).toBe('pole/redis')
    expect(call[1]?.headers).toEqual(
      expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'alpha' }),
    )
  }
})

it('says at the size which quota refused the service', async () => {
  creationRefusal = {
    code: 'quotas.reservation.exceeded',
    title: 'Quota exceeded',
    quota: 'StorageGb',
    limit: 10,
    requested: 12,
  }
  await render()
  await click('New Redis')
  await fill('Name', 'new-cache')
  await fill('Storage (GiB)', '12')
  await submit('Name')
  expect(field('Storage (GiB)').closest('label')!.textContent).toContain(
    'This needs 12 GiB. The tenant quota for storage is 10 GiB',
  )
  expect(field('Name').value).toBe('new-cache')
})

it.each(['1cache', '-cache', 'cache-', 'Cache', 'cache_1', 'a'.repeat(31)])(
  'does not send the invalid Redis name %s',
  async (name) => {
    await render()
    await click('New Redis')
    await fill('Name', name)
    await submit('Name')
    expect(container.querySelector('.create-layout__summary')?.textContent).toContain(
      'Name: Up to 30 lowercase letters, digits or hyphens.',
    )
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  },
)

it('uses the Redis name rule as a pattern that browsers accept', () => {
  const pattern = new RegExp(`^(?:${resourceNamePattern})$`, 'v')
  for (const name of ['a', 'cache', 'orders-cache-2', 'a'.repeat(30)]) {
    expect(pattern.test(name)).toBe(true)
    expect(isResourceName(name)).toBe(true)
  }
  expect(isResourceName('a'.repeat(31))).toBe(false)
})

it('keeps a draft through sections and a reread, shows a refusal at its field and saves only the tags', async () => {
  await open()
  await section('Configuration')
  await fill('Tags', 'cache, updated')
  expect(text()).toContain('Tags from cache to cache, updated')
  await section('Overview')
  await reread()
  await section('Configuration')
  expect(field('Tags').value).toBe('cache, updated')
  await click('Redis services')
  expect(dialog().textContent).toContain('Your changes in orders will be lost.')
  await click('Cancel')
  failUpdate = true
  await submit('Tags')
  expect(field('Tags').closest('label')!.textContent).toContain('Tags must not be blank.')
  expect(field('Tags').value).toBe('cache, updated')
  failUpdate = false
  await submit('Tags')
  expect(saves().at(-1)).toEqual({ tags: ['cache', 'updated'] })
  expect(container.querySelector('.save-bar')).toBeNull()
})

it('does not call another order of the tags a change', async () => {
  redis.tags = ['cache', 'app']
  await open()
  await section('Configuration')
  await fill('Tags', 'app, cache')
  expect(container.querySelector('.save-bar')).toBeNull()
})

it('pages and searches on the server while preserving rows after a failed refresh', async () => {
  await render()
  await click('Next page')
  expect(
    fetchMock.mock.calls.some(
      ([input]) => new URL(String(input)).searchParams.get('pageNumber') === '2',
    ),
  ).toBe(true)
  await fill('Search', 'cache')
  await submit('Search')
  expect(
    fetchMock.mock.calls.some(
      ([input]) => new URL(String(input)).searchParams.get('search') === 'cache',
    ),
  ).toBe(true)
  failList = true
  await reread()
  expect(text()).toContain('orders')
  expect(text()).toContain('Catalog unavailable')
})

it('has read-only viewer controls and represents missing placement without fake readiness', async () => {
  redis.placement = null
  await render('Viewer')
  await click('orders')
  await section('Configuration')
  expect(text()).toContain('Your access does not allow changing these settings.')
  expect(container.querySelector('#app-content input, #app-content select')).toBeNull()
  expect(text()).not.toContain('More actions')
  await section('Overview')
  expect(text()).toContain('vPole knows no deployment of this service, so it has no address.')
  expect(text()).not.toContain('Running now')
})

it('retries only failed deployment, including failed deletion, and confirms delete before sending it', async () => {
  const retried = {
    status: 'DeleteFailed',
    failureCode: 'TransportFailure',
    failedAttempts: 1,
    retryable: true,
  }
  Object.assign(redis.placement!, retried)
  Object.assign(redis, kept)
  await open()
  await click('Retry now')
  expect(
    fetchMock.mock.calls.some(
      ([url, init]) =>
        new URL(String(url)).pathname.endsWith('/resource-deployments/deployment/retry') &&
        init?.method === 'POST',
    ),
  ).toBe(true)
  expect(text()).not.toContain('More actions')
  redis.lifecycle = 'Active'
  Object.assign(redis.placement!, { status: 'Applied', failedAttempts: 0, retryable: false })
  await reread()
  await chooseDeletion()
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)
  await click('Cancel')
  await chooseDeletion()
  await confirmDeletion()
  const [sent] = deletions()
  expect(sent.url.search).toBe('')
  expect(sent.headers).toEqual(
    expect.objectContaining({ 'X-Pole-Tenant-ID': 'alpha', 'If-Match': '"database.1"' }),
  )
  expect(text()).toContain('orders was deleted on')
})

const deletions = () =>
  fetchMock.mock.calls
    .filter(([, init]) => init?.method === 'DELETE')
    .map(([url, init]) => ({ url: new URL(String(url)), headers: init?.headers }))
const dialog = () => container.querySelector('dialog')!
const confirmDeletion = async () => {
  const button = [...dialog().querySelectorAll('button')].find(
    (item) => item.textContent === 'Delete Redis',
  )!
  expect(button.disabled).toBe(false)
  await act(async () => button.click())
}
const connection = (name: string) => ({
  id: `${name}-id`,
  name,
  source: { resourceType: 'pole/web-service', resourceId: 'web', name: 'checkout' },
  destination: { resourceType: 'pole/redis', resourceId: 'database', name: 'orders' },
})

it('confirms the connections on the screen, and shows the new list when they changed', async () => {
  deletion = { confirmation: 'first', visible: [connection('sessions')], hiddenCount: 2 }
  await open()
  await chooseDeletion()
  expect(dialog().textContent).toContain('sessions · checkout → orders')
  expect(dialog().textContent).toContain('and 2 connections in groups you cannot see.')

  deletionRefusal = {
    status: 409,
    code: 'redis-services.connections-not-confirmed',
    title: 'The connections changed',
  }
  deletion = {
    confirmation: 'second',
    visible: [connection('sessions'), connection('jobs')],
    hiddenCount: 1,
  }
  await confirmDeletion()
  expect(dialog().textContent).toContain('The connections changed')
  expect(dialog().textContent).toContain('jobs · checkout → orders')
  expect(dialog().textContent).toContain('and 1 connection in groups you cannot see.')

  deletionRefusal = undefined
  await confirmDeletion()
  expect(deletions().map((item) => item.url.searchParams.get('confirmedConnections'))).toEqual([
    'first',
    'second',
  ])
  expect(container.querySelector('dialog')).toBeNull()
})

it('deletes a service that changed only after the user confirms its current revision', async () => {
  redis.lifecycle = 'Prepared'
  await open()
  await chooseDeletion()
  redis = { ...redis, revision: 2 }
  deletionRefusal = {
    status: 412,
    code: 'redis-services.revision-changed',
    title: 'Redis service changed after you read it',
  }
  await confirmDeletion()
  expect(dialog().textContent).toContain('Redis service changed after you read it')
  deletionRefusal = undefined
  await confirmDeletion()
  expect(deletions().map((item) => item.headers)).toEqual([
    expect.objectContaining({ 'If-Match': '"database.1"' }),
    expect.objectContaining({ 'If-Match': '"database.2"' }),
  ])
})

it('aborts detail reads on tenant change and suppresses their late metadata', async () => {
  let resolve!: (response: Response) => void
  pendingDetails = new Promise((accept) => {
    resolve = accept
  })
  await open()
  const read = fetchMock.mock.calls.find(([url]) =>
    String(url).endsWith('/redis-services/database'),
  )!
  pendingDetails = undefined
  await render('Owner', 'beta')
  await act(async () => resolve(new Response(JSON.stringify({ ...initial, name: 'late-alpha' }))))
  expect((read[1]?.signal as AbortSignal).aborted).toBe(true)
  expect(text()).not.toContain('late-alpha')
})

it('preserves Redis drafts through credential renewal and uses the new token', async () => {
  await render()
  await click('orders')
  await section('Configuration')
  await fill('Tags', 'local-draft')
  await render('Owner', 'alpha', 'renewed-token')
  expect(field('Tags').value).toBe('local-draft')
  await reread()
  const reads = fetchMock.mock.calls.filter(([url]) =>
    String(url).endsWith('/redis-services/database'),
  )
  expect(reads.at(-1)![1]?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer renewed-token' }),
  )
  expect(field('Tags').value).toBe('local-draft')
})

it.each([
  ['Use the new value', 'server-tags', []],
  ['Keep mine', 'local-draft', [{ tags: ['local-draft'] }]],
])('asks at the field about a change of somebody else: %s', async (answer, value, sent) => {
  await open()
  await section('Configuration')
  await fill('Tags', 'local-draft')
  redis = { ...redis, revision: 2, tags: ['server-tags'] }
  await reread()
  expect(text()).toContain('Somebody changed this to “server-tags” while you edited it.')
  await submit('Tags')
  expect(saves()).toEqual([])
  await click(answer)
  expect(field('Tags').value).toBe(value)
  if (container.querySelector('.save-bar')) await submit('Tags')
  expect(saves()).toEqual(sent)
})

it('keeps a draft without a question when somebody changed something else', async () => {
  await open()
  await section('Configuration')
  await fill('Compute profile', 'tiny')
  redis = { ...redis, revision: 2, tags: ['server-tags'] }
  await reread()
  expect(field('Tags').value).toBe('server-tags')
  expect(text()).not.toContain('Somebody changed this')
  await submit('Tags')
  expect(saves()).toEqual([{ tags: ['server-tags'], placement: { computeProfile: 'tiny-name' } }])
})

it('follows the server at a value that the reader took back', async () => {
  await open()
  await section('Configuration')
  await fill('Tags', 'cache, more')
  await fill('Tags', 'cache')
  redis = { ...redis, revision: 2, tags: ['server-tags'] }
  await reread()
  expect(field('Tags').value).toBe('server-tags')
  expect(text()).not.toContain('Somebody changed this')
  expect(container.querySelector('.save-bar')).toBeNull()
})

it('keeps the old value when the reader chose it over the one of somebody else', async () => {
  await open()
  await section('Configuration')
  await fill('Tags', 'local-draft')
  redis = { ...redis, revision: 2, tags: ['server-tags'] }
  await reread()
  await fill('Tags', 'cache')
  redis = { ...redis, revision: 3 }
  await reread()
  expect(field('Tags').value).toBe('cache')
  expect(text()).toContain('Somebody changed this to “server-tags” while you edited it.')
})

it('sends tags that nobody edited as they are', async () => {
  redis.tags = ['a,b']
  await open()
  await section('Configuration')
  await fill('Compute profile', 'tiny')
  await submit('Tags')
  expect(saves()).toEqual([{ tags: ['a,b'], placement: { computeProfile: 'tiny-name' } }])
})

it('says that the settings cannot change without a known deployment', async () => {
  redis.placement = null
  await open()
  await section('Configuration')
  expect(text()).toContain('its settings cannot change now')
  expect(text()).not.toContain('Your access does not allow')
})

it('loads the other change after a refused save, so that the reader can choose and save', async () => {
  await open()
  await section('Configuration')
  await fill('Tags', 'local-draft')
  // Somebody else saves, and this page has not heard about it.
  redis = { ...redis, revision: 2, tags: ['server-tags'] }
  await submit('Tags')
  expect(redis.tags).toEqual(['server-tags'])
  expect(text()).toContain('Somebody changed this to “server-tags” while you edited it.')
  expect(field('Tags').value).toBe('local-draft')
  await click('Keep mine')
  await submit('Tags')
  expect(redis).toMatchObject({ revision: 3, tags: ['local-draft'] })
})

it('says what a restart does to the data before it sends another compute profile', async () => {
  await open()
  await section('Configuration')
  expect(text()).toContain('After a crash it returns to the last copy that it saved')
  expect(text()).not.toContain('Saving restarts Redis')
  await fill('Compute profile', 'tiny')
  expect(text()).toContain(
    'Saving restarts Redis, and applications cannot reach it until it is back.',
  )
  expect(text()).toContain('Nothing is lost if that takes less than 30 seconds.')
  expect(text()).toContain('Redis cannot start again if its data does not fit.')
  expect(container.querySelector('.save-bar__save')!.textContent).toBe('Save and restart')
  await submit('Tags')
  expect(saves()).toEqual([{ tags: ['cache'], placement: { computeProfile: 'tiny-name' } }])
  expect(field('Compute profile').value).toBe('tiny')
  expect(container.querySelector('.save-bar')).toBeNull()
})

it.each([
  ['less memory at most, with the same request', { cpuMillis: 100, memoryMi: 128 }, 128, true],
  ['more memory at most, with a smaller request', { cpuMillis: 50, memoryMi: 64 }, 512, false],
])('compares the memory that Redis can use: %s', async (_name, requests, memoryMi, warns) => {
  offered = { requests, limits: { cpuMillis: 200, memoryMi } }
  await open()
  await section('Configuration')
  await fill('Compute profile', 'tiny')
  expect(text()).toContain('Saving restarts Redis')
  expect(text().includes('The new profile has less memory')).toBe(warns)
})

it('says how to connect without a user or a password', async () => {
  await open()
  const connect = container.querySelector('[aria-label="Connect"]')!.textContent
  expect(connect).toContain('orders.internal')
  expect(connect).toContain('6379')
  expect(connect).toContain('This Redis asks for no user and no password.')
})

it('keeps Git-owned configuration read-only while allowing deployment retry', async () => {
  redis.gitOps = {
    sourceId: 'source',
    sourceUrl: 'https://example.test/repository',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  Object.assign(redis.placement!, { status: 'Failed', failedAttempts: 1, retryable: true })
  await open()
  expect(text()).toContain('Git manages this configuration.')
  expect(text()).not.toContain('More actions')
  await click('Retry now')
  await section('Configuration')
  expect(container.querySelector('#app-content input, #app-content select')).toBeNull()
  expect(text()).not.toContain('Your access does not allow')
  expect(
    fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT' || init?.method === 'DELETE'),
  ).toBe(false)
})

const sentTo = (operation: string) =>
  fetchMock.mock.calls
    .filter(([url]) => String(url).endsWith(`/redis-services/orders/${operation}`))
    .map(([, init]) => [init?.method, new Headers(init?.headers).get('If-Match')])
const offers = (name: string) =>
  [...container.querySelectorAll('button')].some((button) => button.textContent === name)

it('keeps a deleted service with its data and restores it at the version on the screen', async () => {
  Object.assign(redis, kept, { revision: 2 })
  await open()
  expect(text()).toContain('A restore brings back the same data and address')
  expect(container.querySelector('.resource-status')?.textContent).toBe('Deleted')
  expect(text()).toContain('What is kept')
  expect(text()).not.toContain('Running now')
  expect(text()).not.toContain('orders.internal')
  expect(text()).not.toContain('still stopping')

  await click('Restore service')
  expect(sentTo('restore')).toEqual([['POST', '"database.2"']])
  expect(offers('Restore service')).toBe(false)
  expect(text()).toContain('orders.internal')
  expect(text()).not.toContain('It is restored without')
})

it('names the connections that a restore could not bring back', async () => {
  Object.assign(redis, kept)
  endRetention = () => {
    redis = { ...structuredClone(initial), revision: 2 }
    return json({
      id: redis.id,
      placement: redis.placement,
      lostConnections: { visible: [connection('sessions')], hiddenCount: 1 },
    })
  }
  await open()
  await click('Restore service')
  expect(text()).toContain('It is restored without these connections')
  expect(text()).toContain('sessions')
  expect(text()).toContain('and 1 connection in groups you cannot see.')
  await click('Hide')
  expect(text()).not.toContain('It is restored without')
})

it.each([
  ['a running service', 1, kept, 'DeletedStopping'],
  ['a service that never ran', 0, kept, 'DeletedStopping'],
  [
    'an erasure that waits for the next check',
    1,
    { ...kept, deletionDeadlineUtc: '2026-01-02T00:00:00Z' },
    'DeletingStopping',
  ],
])('shows the stop of %s in the list and on the page', async (_, applied, lifecycle, status) => {
  Object.assign(redis, lifecycle)
  Object.assign(redis.placement!, {
    status: 'Pending',
    observedGeneration: applied,
    desiredGeneration: 2,
  })
  await render()
  expect(container.querySelector('.resource-status')?.textContent).toBe(status)
  await click('orders')
  expect(container.querySelector('.resource-status')?.textContent).toBe(status)
})

it.each([true, false])('asks for no endpoints of a deleted service: %s', async (gone) => {
  if (gone) Object.assign(redis, kept)
  await open()
  const details = [...container.querySelectorAll('summary')].find(
    (summary) => summary.textContent === 'Deployment details',
  )!
  await act(async () => details.click())
  expect(text()).toContain('What Kubernetes reported')
  expect(
    fetchMock.mock.calls.some(([url]) => String(url).includes('/resource-connections/endpoints')),
  ).toBe(!gone)
})

it('says that Redis can still run until the cluster has confirmed the stop', async () => {
  Object.assign(redis, kept)
  Object.assign(redis.placement!, { status: 'Pending', desiredGeneration: 2 })
  await render()
  expect(container.querySelector('.resource-status')?.textContent).toBe('DeletedStopping')
  await click('orders')
  expect(container.querySelector('.resource-status')?.textContent).toBe('DeletedStopping')
  expect(text()).toContain(
    'Redis is still stopping. While its cluster is disabled or cannot be reached, it can go on running.',
  )
  expect(text()).not.toContain('Nobody can reach it.')
  expect(offers('Restore service')).toBe(true)
  expect(offers('Erase now')).toBe(true)

  // The regular check of a stopped service repeats its last operation.
  Object.assign(redis.placement!, { status: 'Reconciling', observedGeneration: 2 })
  await reread()
  expect(text()).not.toContain('still stopping')
  expect(text()).toContain('Nobody can reach it. After the date above')
})

it('leaves a service restorable when the quota has no room for it', async () => {
  Object.assign(redis, kept)
  endRetention = () =>
    Promise.resolve(
      Response.json({ title: 'The CPU quota of the tenant is used up' }, { status: 409 }),
    )
  await open()
  await click('Restore service')
  expect(text()).toContain('The CPU quota of the tenant is used up')
  expect(offers('Restore service')).toBe(true)
})

it('erases a service only after a question, and then offers nothing more', async () => {
  Object.assign(redis, kept)
  await open()
  await click('Erase now')
  expect(dialog().textContent).toContain('Erase orders now?')
  expect(sentTo('erase')).toEqual([])
  await click('Cancel')
  await click('Erase now')
  await click('Erase for good')
  expect(sentTo('erase')).toEqual([['POST', '"database.1"']])
  expect(dialog()).toBeNull()
  expect(text()).toContain('The time to restore this service is over.')
  expect(offers('Restore service')).toBe(false)
})

it('shows the newer version when somebody else was faster', async () => {
  Object.assign(redis, kept)
  endRetention = () => {
    redis = { ...structuredClone(initial), revision: 2 }
    return Promise.resolve(Response.json({ title: 'Redis changed' }, { status: 412 }))
  }
  await open()
  await click('Erase now')
  await click('Erase for good')
  expect(dialog()).toBeNull()
  expect(text()).toContain('The service changed after this page loaded it, so nothing was done.')
  expect(text()).toContain('orders.internal')
})

it('offers a restore and an erasure only to those who may do it', async () => {
  Object.assign(redis, kept)
  await render('Viewer')
  await click('orders')
  expect(text()).toContain('Kept until')
  expect(offers('Restore service')).toBe(false)
  expect(offers('Erase now')).toBe(false)
})

it('lets a user erase a service that Git removed, but not restore it', async () => {
  Object.assign(redis, kept, {
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://github.com/example/infra',
      blocker: null,
      pendingRemoval: true,
      configurationApplied: true,
    },
  })
  await open()
  expect(offers('Restore service')).toBe(false)
  expect(offers('Erase now')).toBe(true)
})

it('says in the question what a deletion keeps', async () => {
  deletion = { confirmation: 'first', visible: [connection('sessions')], hiddenCount: 0 }
  await open()
  await chooseDeletion()
  expect(dialog().textContent).toContain('Its data is kept until the scheduled deletion time')
  expect(dialog().textContent).toContain('This also closes these connections:')
  expect(dialog().textContent).toContain('A restore opens it again.')
  await click('Cancel')

  redis.lifecycle = 'Prepared'
  await reread()
  await chooseDeletion()
  expect(dialog().textContent).toContain('It is removed at once and cannot be restored.')
  expect(dialog().textContent).not.toContain('A restore opens it again.')
})
