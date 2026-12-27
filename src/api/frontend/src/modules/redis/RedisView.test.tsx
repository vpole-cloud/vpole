// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster } from '../../test/cluster'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { requiredLabels } from '../../test/requiredLabels'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import type { RedisService } from '../../types'
import type { ResourceDeletionConnections } from '../../data/resourceDeletion'
import { guideModule } from '../guide/GuideModule'
import { redisModule } from './RedisModule'
import { overviewModule } from '../platform/PlatformModules'
import { RedisView } from './RedisView'
import { isResourceName, resourceNamePattern } from '../../data/resourceName'
import { OverviewView } from '../platform/PlatformViews'

const registry = createAppRegistry([
  guideModule,
  { ...redisModule, views: redisModule.views.map((view) => ({ ...view, component: RedisView })) },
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
let root: Root
let container: HTMLDivElement
let redis: RedisService
let deletion: ResourceDeletionConnections
let deletionRefusal: { status: number; code: string; title: string } | undefined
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
  creationRefusal = undefined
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
      const { tags } = JSON.parse(init.body as string)
      redis = { ...redis, tags, revision: redis.revision + 1 }
      return json({ id: redis.id, placement: redis.placement })
    }
    if (url.pathname.endsWith('/redis-services/orders/deletion')) return json(deletion)
    if (url.pathname.endsWith('/redis-services/orders') && init?.method === 'DELETE') {
      if (deletionRefusal)
        return Promise.resolve(
          new Response(JSON.stringify(deletionRefusal), { status: deletionRefusal.status }),
        )
      redis = { ...redis, lifecycle: 'Deleting', revision: redis.revision + 1 }
      return json({ id: redis.id, placement: redis.placement })
    }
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
        { id: 'small', technicalName: 'small-name', displayName: 'Small', isDefault: true },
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
  vi.stubGlobal('fetch', withTenantAccess(fetchMock))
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
async function tab(name: string) {
  await act(async () =>
    [...container.querySelectorAll<HTMLButtonElement>('[role=tab]')]
      .find((element) => visible(element) && element.getAttribute('title') === name)!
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
async function open() {
  await render()
  await click('orders')
}

it('shows the Redis service activity from its resource history', async () => {
  await open()
  await tab('Activity')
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
    'Isolation scope',
    'Storage (GiB)',
    'Storage profile',
    'Compute profile',
  ])
  await fill('Name', 'new-cache')
  await fill('Tags', ' cache, cache, app ')
  await act(async () =>
    field('Name')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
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
  await act(async () =>
    field('Name')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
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
    await act(async () =>
      field('Name')
        .closest('form')!
        .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
    )
    expect(text()).toContain('Start with a letter and end with a letter or digit. Use 1–1000 GiB')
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

it('preserves drafts and typed errors, keeps compute snapshot on update and confirms dirty close', async () => {
  await open()
  await tab('Configuration')
  await fill('Tags', 'cache, updated')
  await tab('Overview')
  await click('Refresh Redis')
  await tab('Configuration')
  expect(field('Tags').value).toBe('cache, updated')
  expect(field('Storage (GiB)').disabled).toBe(true)
  await click('Close orders')
  expect(container.querySelector('dialog')?.textContent).toContain('Discard changes')
  await click('Cancel')
  failUpdate = true
  await act(async () =>
    field('Storage (GiB)')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(text()).toContain('Tags must not be blank.')
  expect(field('Tags').value).toBe('cache, updated')
  failUpdate = false
  await act(async () =>
    field('Storage (GiB)')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(JSON.parse(put[1]!.body as string)).toEqual({ tags: ['cache', 'updated'] })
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
  await act(async () =>
    field('Search')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(
    fetchMock.mock.calls.some(
      ([input]) => new URL(String(input)).searchParams.get('search') === 'cache',
    ),
  ).toBe(true)
  failList = true
  await click('Refresh Redis services')
  expect(text()).toContain('orders')
  expect(text()).toContain('Catalog unavailable')
})

it('has read-only viewer controls and represents missing placement without fake readiness', async () => {
  redis.placement = null
  await render('Viewer')
  await click('orders')
  await tab('Configuration')
  expect(text()).toContain('Redis configuration is read-only.')
  expect(text()).not.toContain('Delete Redis')
  expect(text()).not.toContain('Save changes')
  await tab('Overview')
  expect(text()).toContain('Deployment metadata is unavailable.')
})

it('retries only failed deployment, including failed deletion, and confirms delete before sending it', async () => {
  const retried = {
    status: 'DeleteFailed',
    failureCode: 'TransportFailure',
    failedAttempts: 1,
    retryable: true,
  }
  Object.assign(redis.placement!, retried)
  redis.lifecycle = 'Deleting'
  await open()
  await click('Retry now')
  expect(
    fetchMock.mock.calls.some(
      ([url, init]) =>
        new URL(String(url)).pathname.endsWith('/resource-deployments/deployment/retry') &&
        init?.method === 'POST',
    ),
  ).toBe(true)
  expect(text()).not.toContain('Delete Redis')
  redis.lifecycle = 'Active'
  Object.assign(redis.placement!, { status: 'Applied', failedAttempts: 0, retryable: false })
  await click('Refresh Redis')
  await click('Delete Redis')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)
  await click('Cancel')
  await click('Delete Redis')
  await confirmDeletion()
  const [sent] = deletions()
  expect(sent.url.search).toBe('')
  expect(sent.headers).toEqual(
    expect.objectContaining({ 'X-Pole-Tenant-ID': 'alpha', 'If-Match': '"database.1"' }),
  )
  expect(text()).toContain('This service is being deleted.')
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
  await click('Delete Redis')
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
  await click('Delete Redis')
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
  await tab('Configuration')
  await fill('Tags', 'local-draft')
  await render('Owner', 'alpha', 'renewed-token')
  expect(field('Tags').value).toBe('local-draft')
  await click('Refresh Redis')
  const reads = fetchMock.mock.calls.filter(([url]) =>
    String(url).endsWith('/redis-services/database'),
  )
  expect(reads.at(-1)![1]?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer renewed-token' }),
  )
  expect(field('Tags').value).toBe('local-draft')
})

it('reviews a known concurrent Redis revision before reapplying its draft', async () => {
  await open()
  await tab('Configuration')
  await fill('Tags', 'local-draft')
  redis = { ...redis, revision: 2, tags: ['server-tags'] }
  await click('Refresh Redis')
  expect(text()).toContain('The Redis configuration changed since revision 1')
  await act(async () =>
    field('Tags')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Tags').value).toBe('local-draft')
  await act(async () =>
    field('Tags')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(JSON.parse(put[1]!.body as string)).toEqual({ tags: ['local-draft'] })
})

it('loads the other change after a refused save, so that the draft can be reviewed and saved', async () => {
  const save = () =>
    act(async () =>
      field('Tags')
        .closest('form')!
        .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
    )
  await open()
  await tab('Configuration')
  await fill('Tags', 'local-draft')
  // Somebody else saves, and this page has not heard about it.
  redis = { ...redis, revision: 2, tags: ['server-tags'] }
  await save()
  expect(redis.tags).toEqual(['server-tags'])
  expect(text()).toContain('Redis service changed after you read it')
  expect(text()).toContain('The Redis configuration changed since revision 1')
  expect(text()).toContain('Server tags: server-tags')
  expect(field('Tags').value).toBe('local-draft')
  await click('Review and reapply draft')
  await click('Reapply changes')
  await save()
  expect(redis).toMatchObject({ revision: 3, tags: ['local-draft'] })
})

it('sends a changed compute profile by its name', async () => {
  await open()
  await tab('Configuration')
  await fill('Compute profile', 'small')
  await act(async () =>
    field('Tags')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(JSON.parse(put[1]!.body as string)).toEqual({
    tags: ['cache'],
    placement: { computeProfile: 'small-name' },
  })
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
  expect(text()).not.toContain('Delete Redis')
  await click('Retry now')
  await tab('Configuration')
  expect(text()).toContain('Redis configuration is read-only.')
  expect(text()).not.toContain('Save changes')
  expect(
    fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT' || init?.method === 'DELETE'),
  ).toBe(false)
})
