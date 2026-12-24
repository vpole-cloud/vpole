// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../test/inMenu'
import { act } from 'react'
import { deferred, strictFetch } from '../test/http'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { retryResourceDeployment } from '../api'
import { TestAppShell } from '../test/tenantAccess'
import { withTenantAccess } from '../test/tenantAccessFetch'
import { createAppRegistry } from '../shell/moduleRegistry'
import { useAppServices } from '../shell/AppContext'
import type {
  ResourceDeploymentOperation,
  ResourceDeploymentOperationsPage,
  ResourcePlacement,
} from '../types'
import { ResourceOperations } from './ResourceOperations'
import { resourceDeploymentPermissions } from '../modules/operations/permissions'

function View() {
  const { api, tenant } = useAppServices()
  return (
    <ResourceOperations
      filter={{ resourceGroupId: 'group' }}
      onRetry={
        tenant.can(resourceDeploymentPermissions.write, { resourceGroupId: 'group' })
          ? (operation, signal) =>
              retryResourceDeployment(
                api.baseUrl,
                operation.deployment.id,
                operation.deployment.placement.deploymentRevision!,
                operation.deployment.placement.desiredOperation!,
                api.token,
                api.tenantId,
                signal,
              )
          : undefined
      }
    />
  )
}
const registry = createAppRegistry([
  {
    id: 'test',
    views: [
      {
        id: 'operations',
        label: 'Operations',
        path: '/operations',
        navigation: inMenu,
        component: View,
        access: 'tenant',
      },
    ],
    resourceTypes: [{ id: 'pole/test', label: 'Test', viewId: 'operations' }],
  },
])
const placement = (id: string): ResourcePlacement => ({
  deploymentId: id,
  deploymentTargetId: id,
  isolationScopeId: 'scope',
  runtimeCellId: 'cell',
  desiredGeneration: 2,
  observedGeneration: 2,
  deploymentRevision: 7,
  resourceRevision: 2,
  fixedReplicas: 1,
  desiredOperation: 'Apply',
  failedAttempts: 0,
  retryable: false,
  retryNotBeforeUtc: null,
  status: 'Applied',
  compute: {
    displayName: 'Small',
    profile: { computeProfileId: 'small' },
    requests: { cpuMillis: 100, memoryMi: 128 },
    limits: { cpuMillis: 200, memoryMi: 256 },
    extendedResources: [],
  },
  endpoints: [],
})
const operation = (id: string, failed = false): ResourceDeploymentOperation => ({
  deployment: {
    id,
    resourceType: 'pole/test',
    resourceId: id,
    resourceGroupId: 'group',
    placement: {
      ...placement(id),
      status: failed ? 'Failed' : 'Applied',
      failureCode: failed ? 'KubernetesApplyFailed' : undefined,
      failedAttempts: failed ? 2 : 0,
      retryable: failed,
    },
    createdAtUtc: new Date().toISOString(),
    updatedAtUtc: new Date().toISOString(),
  },
  resourceDisplayName: id,
  phase: failed ? 'Failed' : 'Applied',
  attemptCount: failed ? 2 : 0,
  sinceUtc: new Date().toISOString(),
  retryable: failed,
  retryNotBeforeUtc: null,
})
const native = (id: string, ready = true) => ({
  deploymentId: id,
  deploymentRevision: 7,
  desiredGeneration: 2,
  checkedAtUtc: new Date().toISOString(),
  observation: {
    kind: 'Observed',
    ready,
    rolloutCurrent: ready,
    desiredReplicas: 1,
    currentReplicas: ready ? 1 : 2,
    updatedReplicas: 1,
    readyReplicas: 1,
    availableReplicas: 1,
    podsTruncated: false,
    pods: [
      {
        name: `${id}-pod`,
        phase: 'Running',
        ready: true,
        currentGeneration: ready,
        restartCount: 3,
        reasons: ['CrashLoopBackOff'],
      },
    ],
    events: [],
    eventsUnavailableReason: null,
  },
})
let root: Root
let container: HTMLDivElement
let data: ResourceDeploymentOperationsPage
let nativeReady: boolean
let failedRefresh: boolean
let retryConflict: boolean
let oldRequest: Promise<Response> | undefined
let heldOperations: Promise<Response> | undefined
const requests = strictFetch()
const fetchMock = requests.fetch
const json = (value: unknown) => Promise.resolve(new Response(JSON.stringify(value)))
beforeEach(() => {
  requests.reset()
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  window.history.replaceState(null, '', '/operations')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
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
  data = {
    items: [operation('healthy'), operation('failed', true)],
    totalCount: 2,
    pageNumber: 1,
    pageSize: 10,
    checkedAtUtc: new Date().toISOString(),
    counts: { waiting: 0, accepted: 0, running: 0, applied: 1, retrying: 1, failed: 0 },
  }
  nativeReady = true
  failedRefresh = false
  retryConflict = false
  oldRequest = undefined
  heldOperations = undefined
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname.endsWith('/operations')) {
      if (oldRequest && (init?.headers as Record<string, string>)['X-Pole-Tenant-ID'] === 'old')
        return oldRequest
      if (heldOperations) return heldOperations
      return failedRefresh
        ? Promise.resolve(new Response('raw-secret-canary', { status: 503 }))
        : json(data)
    }
    if (url.pathname.endsWith('/observation')) {
      const id = url.pathname.split('/').at(-2)!
      return id === 'healthy'
        ? json(native(id, nativeReady))
        : json({
            deploymentId: id,
            deploymentRevision: 7,
            desiredGeneration: 2,
            checkedAtUtc: new Date().toISOString(),
            observation: { kind: 'Unavailable', reason: 'TargetUnavailable' },
          })
    }
    if (url.pathname.endsWith('/retry')) {
      if (retryConflict) return Promise.resolve(new Response('raw-secret-canary', { status: 409 }))
      data = {
        ...data,
        items: [operation('healthy'), { ...operation('failed'), phase: 'Accepted' }],
        counts: { ...data.counts, failed: 0, accepted: 1 },
      }
      return json({})
    }
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(fetchMock))
})
afterEach(async () => {
  vi.useRealTimers()
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
})
async function render(tenantId = 'active', role: 'Owner' | 'Viewer' = 'Owner', token = 'token') {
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
          activeTenantId: tenantId,
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
}
const text = () => container.querySelector('#app-content')!.textContent!
async function click(label: string) {
  await act(async () =>
    [...container.querySelectorAll('button')]
      .find((button) => button.textContent === label)!
      .click(),
  )
}

it('separates Applied from current readiness and preserves a failed sibling target', async () => {
  nativeReady = false
  await render()
  expect(text()).toContain('Applied')
  expect(text()).toContain('Rollout in progress')
  expect(
    [...container.querySelectorAll('.status-pill')].some(
      (element) => element.textContent === 'Ready',
    ),
  ).toBe(false)
  expect(text()).toContain('KubernetesApplyFailed')
  expect(text()).toContain('selected target is unavailable')
  expect(text()).toContain('Restarts')
  expect(text()).toContain('earlier generation')
  nativeReady = true
  await click('Refresh readiness')
  expect(text()).toContain('Ready')
  expect(text()).toContain('KubernetesApplyFailed')
  for (const [, init] of fetchMock.mock.calls)
    expect(init?.headers).toEqual(
      expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'active' }),
    )
})

it('retries only the confirmed failed revision and restores saved operation state on remount', async () => {
  await render()
  await click('Retry this apply')
  expect(container.querySelector('dialog')?.textContent).toContain(
    'Only deployment failed on target failed',
  )
  await click('Retry selected operation')
  const writes = fetchMock.mock.calls.filter(([, init]) => init?.method === 'POST')
  expect(writes).toHaveLength(1)
  const url = new URL(String(writes[0][0]))
  expect(url.pathname).toContain('/failed/retry')
  expect(url.searchParams.get('expectedRevision')).toBe('7')
  expect(url.searchParams.get('expectedOperation')).toBe('Apply')
  await act(async () => root.unmount())
  root = createRoot(container)
  await render()
  expect(text()).toContain('Accepted 1')
  expect(text()).toContain('healthy')
  expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'POST')).toHaveLength(1)
})

it('marks failed refresh stale and keeps safe conflict recovery without raw server messages', async () => {
  await render()
  retryConflict = true
  await click('Retry this apply')
  await click('Retry selected operation')
  expect(text()).toContain('operation changed')
  expect(text()).not.toContain('raw-secret-canary')
  await click('Cancel')
  failedRefresh = true
  await click('Refresh operations')
  expect(text()).toContain('Previous operation state is stale')
  expect(text()).toContain('healthy')
  expect(
    [...container.querySelectorAll('button')].find(
      (button) => button.textContent === 'Retry this apply',
    )?.disabled,
  ).toBe(true)
})

it('clears old tenant reads immediately, ignores late results, and keeps viewer actions read-only', async () => {
  let resolve!: (value: Response) => void
  oldRequest = new Promise((complete) => {
    resolve = complete
  })
  await render('old')
  const oldSignal = fetchMock.mock.calls.find(([url]) => String(url).includes('/operations'))![1]!
    .signal!
  data = { ...data, items: [operation('new-tenant')], counts: { ...data.counts, retrying: 0 } }
  await render('new', 'Viewer')
  expect(oldSignal.aborted).toBe(true)
  await act(async () =>
    resolve(new Response(JSON.stringify({ ...data, items: [operation('foreign-canary', true)] }))),
  )
  expect(text()).toContain('new-tenant')
  expect(text()).not.toContain('foreign-canary')
  expect(text()).not.toContain('Retry this apply')
})

it('coalesces polling of slow operation reads and preserves a confirmation through token renewal', async () => {
  vi.useFakeTimers()
  await render()
  await click('Retry this apply')
  await render('active', 'Owner', 'renewed-token')
  expect(container.querySelector('dialog')?.textContent).toContain('Only deployment failed')
  const original = fetchMock.getMockImplementation()!
  let complete!: (response: Response) => void
  let first = true
  fetchMock.mockImplementation((url, init) => {
    if (String(url).includes('/operations?') && first) {
      first = false
      return new Promise((resolve) => {
        complete = resolve
      })
    }
    return original(url, init)
  })
  await act(async () => {
    await vi.advanceTimersByTimeAsync(20000)
  })
  const inFlight = fetchMock.mock.calls
    .filter(([url]) => String(url).includes('/operations?'))
    .at(-1)!
  const count = fetchMock.mock.calls.filter(([url]) => String(url).includes('/operations?')).length
  await act(async () => {
    await vi.advanceTimersByTimeAsync(60000)
  })
  expect(fetchMock.mock.calls.filter(([url]) => String(url).includes('/operations?'))).toHaveLength(
    count,
  )
  expect(inFlight[1]?.signal?.aborted).toBe(false)
  expect(inFlight[1]?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer renewed-token' }),
  )
  await act(async () => complete(new Response(JSON.stringify(data))))
  await click('Retry selected operation')
  expect(fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')![1]?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer renewed-token' }),
  )
})

const retryWrites = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'POST')
const retryChoice = () =>
  [...container.querySelectorAll<HTMLButtonElement>('button')].find(
    (button) => button.textContent === 'Retry this apply',
  )!
const retryConfirm = () =>
  [...container.querySelectorAll<HTMLButtonElement>('button')].find(
    (button) => button.textContent === 'Retry selected operation',
  )!

it('opens an exact failed-operation confirmation during a healthy held metadata refresh and emits only its captured retry command', async () => {
  await render()
  const held = deferred<Response>()
  heldOperations = held.promise
  await click('Refresh operations')
  expect.soft(retryChoice().disabled).toBe(false)
  await click('Retry this apply')
  expect(container.querySelector('dialog')?.textContent).toContain('Only deployment failed')
  expect(retryConfirm().disabled).toBe(false)
  expect(retryWrites()).toHaveLength(0)
  const inFlight = fetchMock.mock.calls
    .filter(([url]) => String(url).includes('/operations?'))
    .at(-1)!
  expect(inFlight[1]?.signal?.aborted).toBe(false)
  heldOperations = undefined
  await act(async () => held.resolve(new Response(JSON.stringify(data))))
  await click('Retry selected operation')
  expect(retryWrites()).toHaveLength(1)
  const url = new URL(String(retryWrites()[0][0]))
  expect(url.pathname).toContain('/failed/retry')
  expect(url.searchParams.get('expectedRevision')).toBe('7')
  expect(url.searchParams.get('expectedOperation')).toBe('Apply')
  expect(retryWrites()[0][1]?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'active' }),
  )
})

it('keeps an open retry actionable during a healthy read but blocks a failed read and held failed retry', async () => {
  await render()
  await click('Retry this apply')
  const dialog = container.querySelector('dialog')!
  const held = deferred<Response>()
  heldOperations = held.promise
  await click('Refresh operations')
  expect(container.querySelector('dialog')).toBe(dialog)
  expect(retryConfirm().disabled).toBe(false)
  heldOperations = undefined
  await act(async () => held.resolve(new Response(JSON.stringify(data))))
  failedRefresh = true
  await click('Refresh operations')
  expect.soft(retryConfirm().disabled).toBe(true)
  await click('Retry selected operation')
  expect(retryWrites()).toHaveLength(0)
  const retry = deferred<Response>()
  heldOperations = retry.promise
  failedRefresh = false
  await click('Refresh operations')
  expect(retryConfirm().disabled).toBe(true)
  heldOperations = undefined
  await act(async () => retry.resolve(new Response(JSON.stringify(data))))
  expect(retryConfirm().disabled).toBe(false)
})

it.each(['revision', 'operation', 'phase', 'retryable', 'missing'] as const)(
  'blocks an open retry when fresh metadata changes its selected %s context',
  async (change) => {
    await render()
    await click('Retry this apply')
    const held = deferred<Response>()
    heldOperations = held.promise
    await click('Refresh operations')
    let changed = data.items[1]
    if (change === 'revision')
      changed = {
        ...changed,
        deployment: {
          ...changed.deployment,
          placement: { ...changed.deployment.placement, deploymentRevision: 8 },
        },
      }
    if (change === 'operation')
      changed = {
        ...changed,
        deployment: {
          ...changed.deployment,
          placement: { ...changed.deployment.placement, desiredOperation: 'Delete' },
        },
      }
    if (change === 'phase') changed = { ...changed, phase: 'Accepted' }
    if (change === 'retryable') changed = { ...changed, retryable: false }
    data = { ...data, items: change === 'missing' ? [data.items[0]] : [data.items[0], changed] }
    heldOperations = undefined
    await act(async () => held.resolve(new Response(JSON.stringify(data))))
    expect.soft(retryConfirm().disabled).toBe(true)
    await click('Retry selected operation')
    expect(retryWrites()).toHaveLength(0)
  },
)

it('keeps initial metadata absence and a changed tenant or Viewer role from authorizing retry', async () => {
  const held = deferred<Response>()
  heldOperations = held.promise
  await render()
  expect(container.querySelector('dialog')).toBeNull()
  expect(retryChoice()).toBeUndefined()
  heldOperations = undefined
  await act(async () => held.resolve(new Response(JSON.stringify(data))))
  await click('Retry this apply')
  await render('active', 'Viewer')
  expect(container.querySelector('dialog')).toBeNull()
  expect(retryWrites()).toHaveLength(0)
  await render('active', 'Owner')
  await click('Retry this apply')
  await render('another', 'Owner')
  expect(container.querySelector('dialog')).toBeNull()
  expect(retryWrites()).toHaveLength(0)
})
