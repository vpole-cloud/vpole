// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect, type ComponentType } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { requiredLabels } from '../../test/requiredLabels'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { useQuerySession, type QuerySession } from '../../data/querySession'
import type { PostgresCluster } from '../../types'
import { postgresModule } from './PostgresModule'
import { NewPostgresPage } from './NewPostgresPage'
import { postgresSections } from './pages'
import { PostgresListPage } from './PostgresListPage'
import { PostgresPage } from './PostgresPage'

const selectTenant = vi.fn()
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
  {
    ...postgresModule,
    views: postgresModule.views.map((view) => ({
      ...view,
      component: observed(PostgresListPage),
      pages: {
        new: observed(NewPostgresPage),
        resource: { component: observed(PostgresPage), sections: postgresSections },
      },
    })),
  },
])
const initial: PostgresCluster = {
  id: 'database',
  name: 'orders',
  resourceGroupId: 'group',
  revision: 1,
  lifecycle: 'Active',
  spec: {
    version: 17,
    replicationMode: 'Asynchronous',
    instances: 1,
    storage: 1,
    storageProfileId: 'disk',
  },
  placement: {
    deploymentId: 'deployment',
    isolationScopeId: 'scope',
    runtimeCellId: 'cell',
    deploymentTargetId: 'target',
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
    endpoints: [{ kind: 'PostgreSql', host: 'orders.internal', port: 5432, scheme: 'postgresql' }],
  },
}
let root: Root
let container: HTMLDivElement
let cluster: PostgresCluster
let failUpdate: boolean
let conflictUpdate: boolean
let acceptedWithoutRefresh: boolean
let failDetails: boolean
let missing: number | undefined
let pendingReveal: Promise<Response> | undefined
let pendingDetails: Promise<Response> | undefined
const requests = strictFetch()
const fetchMock = requests.fetch
const json = (value: unknown) => Promise.resolve(new Response(JSON.stringify(value)))
const paged = (items: unknown[]) => ({
  items,
  pageNumber: 1,
  pageSize: 8,
  totalCount: items.length,
})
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
  sessionStorage.clear()
  window.history.replaceState({}, '', '/postgres')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  cluster = structuredClone(initial)
  failUpdate = false
  conflictUpdate = false
  acceptedWithoutRefresh = false
  failDetails = false
  missing = undefined
  pendingReveal = undefined
  pendingDetails = undefined
  requests.reset()
  fetchMock.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    if (url.pathname.endsWith('/supported-versions')) return json({ from: 16, to: 17 })
    if (url.pathname.endsWith('/audit-records/resource'))
      return json({
        items: [
          {
            id: 'audit-1',
            actionId: 'pole/postgresql.updated',
            occurredAtUtc: '2026-01-01T00:00:00Z',
            actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
            subjects: [
              {
                type: 'pole/postgresql',
                id: url.searchParams.get('resourceId'),
                name: 'subject',
                resourceGroupId: 'group',
              },
            ],
            changes: [{ field: 'instances', values: { before: '1', after: '3' } }],
            visibility: 'ResourceReaders',
          },
        ],
        nextCursor: null,
      })
    if (url.pathname.endsWith('/connection-string'))
      return pendingReveal ?? json({ connectionString: 'ephemeral-credential' })
    if (url.pathname.endsWith('/password'))
      return json({ id: cluster.id, placement: cluster.placement })
    if (url.pathname.endsWith('/postgres/'))
      return init?.method === 'POST' ? json(cluster) : json(paged([cluster]))
    if (url.pathname.endsWith('/postgres/database')) {
      if (missing) return Promise.resolve(new Response('{}', { status: missing }))
      if (!init?.method && failDetails)
        return Promise.resolve(new Response('Metadata refresh unavailable', { status: 503 }))
      if (!init?.method && pendingDetails) return pendingDetails
      if (init?.method === 'PUT') {
        if (conflictUpdate) {
          cluster = { ...cluster, revision: 2, spec: { ...cluster.spec, instances: 3 } }
          return Promise.resolve(
            new Response(
              JSON.stringify({
                code: 'postgres.update.concurrent-change',
                title: 'Configuration changed',
              }),
              { status: 409 },
            ),
          )
        }
        if (failUpdate)
          return Promise.resolve(
            new Response(
              JSON.stringify({
                title: 'Validation failed',
                errors: { 'Body.Storage': ['Cannot shrink storage.'] },
              }),
              { status: 400 },
            ),
          )
        cluster = {
          ...cluster,
          revision: cluster.revision + 1,
          spec: { ...cluster.spec, ...JSON.parse(init.body as string) },
        }
        if (acceptedWithoutRefresh) failDetails = true
      }
      return json(cluster)
    }
    if (url.pathname.endsWith('/resource-groups'))
      return json(
        paged([{ id: 'group', name: 'Applications', tags: [], description: '', resourceCount: 1 }]),
      )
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
    if (url.pathname.endsWith('/deployment-targets/available'))
      return json([{ id: 'target', displayName: 'Local cluster' }])
    if (url.pathname.endsWith('/compute-profiles/available'))
      return json([
        { id: 'small', displayName: 'Small', isDefault: true },
        { id: 'large', displayName: 'Large', isDefault: false },
      ])
    if (url.pathname.endsWith('/storage-profiles'))
      return json([{ id: 'disk', displayName: 'Standard disk', isDefault: true }])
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
        deploymentRevision: cluster.placement?.deploymentRevision,
        desiredGeneration: cluster.placement?.desiredGeneration,
        checkedAtUtc: new Date().toISOString(),
        observation: { kind: 'Unavailable', reason: 'Unsupported' },
      })
    if (url.pathname.endsWith('/resource-connections/endpoints'))
      return json({
        availability: 'Supported',
        endpoints: [],
        topology: { status: 'NotEvaluated', reasons: [] },
      })
    if (url.pathname.endsWith('/retry')) return json({})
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
  const other = { ...tenant, id: 'gamma', name: 'gamma' }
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
          items: [tenant, other],
          activeTenant: tenant,
          activeTenantId: tenant.id,
          selectTenant,
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
}
const dialog = () => container.querySelector('dialog')?.textContent
const stored = () => JSON.stringify([{ ...localStorage }, { ...sessionStorage }])
const status = () => container.querySelector('.page-header__title')?.textContent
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
async function open() {
  await render()
  await click('orders')
}

it('registers typed resource routing, pages the catalog and discovers PostgreSQL choices', async () => {
  await render()
  await click('New PostgreSQL')
  expect(requiredLabels(container)).toEqual([
    'Name',
    'Resource group',
    'Isolation scope',
    'Deployment target',
    'Version',
    'Instances',
    'Storage per instance (GiB)',
    'Storage profile',
    'Compute profile',
    'Database password',
  ])
  expect(field('Isolation scope').value).toBe('scope')
  expect(field('Deployment target').value).toBe('target')
  for (const call of fetchMock.mock.calls.filter(([url]) =>
    /compute-profiles|deployment-targets|storage-profiles/.test(String(url)),
  )) {
    expect(new URL(String(call[0])).searchParams.get('resourceType')).toBe('pole/postgresql')
    if (/storage-profiles|compute-profiles/.test(String(call[0])))
      expect(new URL(String(call[0])).searchParams.get('deploymentTargetId')).toBe('target')
    expect(call[1]?.headers).toEqual(
      expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'alpha' }),
    )
  }
  await fill('Name', 'new-database')
  await fill('Database password', 'write-only-test-value')
  expect(stored()).not.toContain('write-only-test-value')
  await click('PostgreSQL databases')
  expect(dialog()).toContain('Your changes in New PostgreSQL database will be lost.')
  await click('Cancel')
  expect(field('Name').value).toBe('new-database')
  await click('PostgreSQL databases')
  await click('Discard and continue')
  await click('New PostgreSQL')
  expect(field('Database password').value).toBe('')
  expect(field('Name').value).toBe('')
})

it('requires an explicit synchronous HA selection and at least three instances', async () => {
  await render()
  await click('New PostgreSQL')
  expect(field('Replication mode').value).toBe('Asynchronous')
  await fill('Name', 'metadata-host')
  await fill('Database password', 'test-only-password')
  await fill('Replication mode', 'SynchronousHa')
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  await fill('Instances', '3')
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const created = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')!
  expect(JSON.parse(created[1]!.body as string)).toMatchObject({
    instances: 3,
    replicationMode: 'SynchronousHa',
  })
})

it('saves synchronous HA explicitly and preserves it in a conflicting draft', async () => {
  await open()
  await section('Configuration')
  await fill('Replication mode', 'SynchronousHa')
  await fill('Instances', '3')
  cluster = { ...cluster, revision: 2, spec: { ...cluster.spec, storage: 5 } }
  await click('Refresh database')
  expect(field('Replication mode').value).toBe('SynchronousHa')
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Replication mode').value).toBe('SynchronousHa')
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const saved = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(JSON.parse(saved[1]!.body as string)).toEqual({
    expectedRevision: 2,
    instances: 3,
    replicationMode: 'SynchronousHa',
  })
})

it('preserves configuration drafts through sections and refresh, confirms leaving them and maps field errors', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  await section('Overview')
  await click('Refresh database')
  await section('Configuration')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  await click('PostgreSQL databases')
  expect(dialog()).toContain('Your changes in orders will be lost.')
  await click('Cancel')
  failUpdate = true
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(text()).toContain('Cannot shrink storage.')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  failUpdate = false
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(JSON.parse(put[1]!.body as string)).toEqual({ expectedRevision: 1, storage: 2 })
})

it('keeps Git-owned configuration read-only while allowing credential operations', async () => {
  cluster.gitOps = {
    sourceId: 'source',
    sourceUrl: '/api/v1/gitops/sources/source',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  await open()
  expect(text()).toContain('Git manages this configuration.')
  expect(text()).not.toContain('Delete database')
  await section('Configuration')
  expect(text()).toContain('Database configuration is read-only.')
  await section('Credentials')
  await click('Reveal connection string')
  expect(container.querySelector('textarea')?.value).toBe('ephemeral-credential')
  expect(text()).toContain('Rotate password')
})

it('clears revealed values on section change, role downgrade and tenant change', async () => {
  await open()
  await section('Credentials')
  await click('Reveal connection string')
  expect(container.querySelector('textarea')?.value).toBe('ephemeral-credential')
  expect(stored()).not.toContain('ephemeral-credential')
  await section('Overview')
  expect(container.querySelector('textarea')).toBeNull()
  await section('Credentials')
  expect(container.querySelector('textarea')).toBeNull()
  await click('Reveal connection string')
  await render('Viewer')
  expect(container.querySelector('textarea')).toBeNull()
  expect(text()).not.toContain('Delete database')
  expect(
    fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/connection-string')),
  ).toHaveLength(2)
  await render('Owner', 'beta')
  expect(container.querySelector('textarea')).toBeNull()
})

it('shows the database activity and keeps a revealed connection string out of it', async () => {
  await open()
  await section('Activity')
  const history = () =>
    fetchMock.mock.calls
      .map(([url]) => new URL(String(url), 'http://localhost'))
      .filter((url) => url.pathname.endsWith('/audit-records/resource'))
  expect(text()).toContain('instances: 1 → 3')
  expect(history().at(-1)?.searchParams.get('resourceType')).toBe('pole/postgresql')
  expect(history().at(-1)?.searchParams.get('resourceId')).toBe(cluster.id)
  await section('Credentials')
  await click('Reveal connection string')
  expect(container.querySelector('textarea')?.value).toBe('ephemeral-credential')
  await section('Activity')
  expect(text()).not.toContain('ephemeral-credential')
  expect(JSON.stringify(history())).not.toContain('ephemeral-credential')
})

it('does not reveal a late response after browser blur', async () => {
  let resolve!: (value: Response) => void
  pendingReveal = new Promise((accept) => {
    resolve = accept
  })
  await open()
  await section('Credentials')
  await click('Reveal connection string')
  const call = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/connection-string'))!
  await act(async () => {
    window.dispatchEvent(new Event('blur'))
    resolve(new Response(JSON.stringify({ connectionString: 'late-secret' })))
  })
  expect((call[1]?.signal as AbortSignal).aborted).toBe(true)
  expect(container.querySelector('textarea')).toBeNull()
})

it('keeps credentials unavailable until the current generation is applied', async () => {
  cluster.placement.observedGeneration = 0
  await open()
  await section('Credentials')
  const reveal = [...container.querySelectorAll<HTMLButtonElement>('button')].find(
    (element) => element.textContent === 'Reveal connection string',
  )!
  expect(reveal.disabled).toBe(true)
})

it('polls the actual wire pending state without claiming readiness', async () => {
  cluster.placement.status = 'Pending'
  cluster.placement.observedGeneration = 0
  const interval = vi.spyOn(window, 'setInterval')
  await open()
  expect(interval).toHaveBeenCalledWith(expect.any(Function), 2500)
  expect(text()).toContain('Deployed means that the configuration was applied.')
  interval.mockRestore()
})

it('confirms deletion before issuing a tenant-scoped mutation', async () => {
  await open()
  await click('Delete database')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)
  await click('Cancel')
  await click('Delete database')
  await click('Delete database')
  const deletion = fetchMock.mock.calls.find(([, init]) => init?.method === 'DELETE')!
  expect(deletion[1]?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'alpha' }),
  )
})

it('allows a writer to retry failed deletion without enabling configuration changes', async () => {
  cluster.lifecycle = 'Deleting'
  Object.assign(cluster.placement, {
    status: 'DeleteFailed',
    desiredOperation: 'Delete',
    failedAttempts: 1,
    retryable: true,
  })
  await open()
  await click('Retry now')
  expect(
    fetchMock.mock.calls.some(
      ([url, init]) =>
        new URL(String(url)).pathname.endsWith('/resource-deployments/deployment/retry') &&
        init?.method === 'POST',
    ),
  ).toBe(true)
  expect(text()).not.toContain('Delete database')
  await section('Configuration')
  expect(text()).toContain('Database configuration is read-only.')
})

it('confirms leaving an unsaved password rotation and forgets it afterwards', async () => {
  await open()
  await section('Credentials')
  await fill('New database password', 'unsubmitted-value')
  await click('PostgreSQL databases')
  expect(dialog()).toContain('Discard unsaved changes?')
  await click('Cancel')
  expect(field('New database password').value).toBe('unsubmitted-value')
  await click('PostgreSQL databases')
  await click('Discard and continue')
  await click('orders')
  await section('Credentials')
  expect(field('New database password').value).toBe('')
  expect(stored()).not.toContain('unsubmitted-value')
})

it('requires explicit reapplication of changed fields after a concurrent scale', async () => {
  await open()
  await section('Configuration')
  await fill('Compute profile', 'large')
  cluster = { ...cluster, revision: 2, spec: { ...cluster.spec, instances: 3, storage: 10 } }
  await click('Refresh database')
  expect(field('Instances').value).toBe('1')
  expect(text()).toContain('The server configuration changed since revision 1')
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Instances').value).toBe('3')
  expect(field('Storage per instance (GiB)').value).toBe('10')
  expect(field('Compute profile').value).toBe('large')
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(JSON.parse(put[1]!.body as string)).toEqual({
    expectedRevision: 2,
    computeProfileId: 'large',
  })
})

it('discards a conflicting draft in favor of the current server revision', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  cluster = { ...cluster, revision: 2, spec: { ...cluster.spec, instances: 3, storage: 10 } }
  await click('Refresh database')
  await click('Discard changes')
  await click('Discard changes')
  expect(field('Instances').value).toBe('3')
  expect(field('Storage per instance (GiB)').value).toBe('10')
  expect(text()).not.toContain('The server configuration changed since revision')
})

it('refreshes a stale write conflict and keeps its draft until explicit review', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  conflictUpdate = true
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(text()).toContain('The server configuration changed since revision 1')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  conflictUpdate = false
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Instances').value).toBe('3')
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const puts = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
  expect(JSON.parse(puts[1]![1]!.body as string)).toEqual({ expectedRevision: 2, storage: 2 })
})

it('preserves its draft on token renewal and sends the current credential', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  const before = fetchMock.mock.calls.length
  await render('Owner', 'alpha', 'renewed-token')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  await click('Refresh database')
  const reads = fetchMock.mock.calls
    .slice(before)
    .filter(([url]) => String(url).endsWith('/postgres/database'))
  expect(reads).toHaveLength(1)
  expect(reads[0]![1]?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer renewed-token' }),
  )
  expect(field('Storage per instance (GiB)').value).toBe('2')
})

it('does not cancel a slow PostgreSQL refresh when polling repeats', async () => {
  cluster.placement.status = 'Pending'
  cluster.placement.observedGeneration = 0
  const interval = vi.spyOn(window, 'setInterval')
  await open()
  let resolve!: (response: Response) => void
  pendingDetails = new Promise((accept) => {
    resolve = accept
  })
  await click('Refresh database')
  const reads = fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/postgres/database'))
  const call = reads.at(-1)!
  const callback = interval.mock.calls.find(
    ([, milliseconds]) => milliseconds === 2500,
  )![0] as () => void
  await act(async () => {
    callback()
    callback()
  })
  expect((call[1]?.signal as AbortSignal).aborted).toBe(false)
  expect(
    fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/postgres/database')),
  ).toHaveLength(reads.length)
  await act(async () => {
    pendingDetails = undefined
    cluster.placement.status = 'Applied'
    cluster.placement.observedGeneration = 1
    resolve(new Response(JSON.stringify(cluster)))
  })
  expect(text()).toContain('Database overview')
  expect(status()).toBe('ordersDeployed')
  interval.mockRestore()
})

it('keeps passwords and revealed connections outside both query and mutation caches', async () => {
  await render()
  await click('New PostgreSQL')
  await fill('Name', 'new-database')
  await fill('Database password', 'write-only-test-value')
  await act(async () =>
    field('Name')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const cache = () =>
    JSON.stringify({
      queries: querySession.client
        .getQueryCache()
        .getAll()
        .map((query) => query.state),
      mutations: querySession.client
        .getMutationCache()
        .getAll()
        .map((mutation) => mutation.state),
    })
  expect(cache()).not.toContain('write-only-test-value')
  await section('Credentials')
  await click('Reveal connection string')
  expect(container.querySelector('textarea')?.value).toBe('ephemeral-credential')
  expect(cache()).not.toContain('ephemeral-credential')
  expect(querySession.client.getMutationCache().getAll()).toHaveLength(0)
})

it('keeps an accepted write distinct from a failed refresh and blocks duplicate saves', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  acceptedWithoutRefresh = true
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(text()).toContain(
    'Configuration was accepted. Refresh the database to load its new revision.',
  )
  expect(text()).toContain('Metadata refresh unavailable')
  expect(
    [...container.querySelectorAll<HTMLButtonElement>('button')].find(
      (button) => visible(button) && button.textContent === 'Save changes',
    )!.disabled,
  ).toBe(true)
  await act(async () =>
    field('Instances')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')).toHaveLength(1)
  failDetails = false
  await click('Refresh database')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  expect(text()).not.toContain('Refresh the database to load its new revision.')
})

it('shows the deployment status once, and the state of the resource only when it is unusual', async () => {
  await open()
  expect(status()).toBe('ordersDeployed')
  expect(text()).toContain('Database overview')
  const badges = () => [...container.querySelectorAll('.status')].map((badge) => badge.textContent)
  expect(badges().filter((badge) => badge === 'Deployed')).toHaveLength(1)
  expect(badges()).not.toContain('Active')
  cluster = {
    ...cluster,
    lifecycle: 'Deleting',
    placement: {
      ...cluster.placement,
      status: 'Reconciling',
      desiredGeneration: 2,
      desiredOperation: 'Delete',
    },
  }
  await click('Refresh database')
  expect(status()).toBe('ordersDeleting')
})

it('replaces the creation page with the page of the new database', async () => {
  await render()
  await click('New PostgreSQL')
  await fill('Name', 'orders')
  await fill('Database password', 'write-only-test-value')
  const entries = window.history.length
  await act(async () =>
    field('Name')
      .closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(dialog()).toBeUndefined()
  expect(window.location.pathname).toBe('/postgres/database')
  expect(window.history.length).toBe(entries)
  expect(status()).toBe('ordersDeployed')
})

it('offers the other tenants for a database that this one does not have', async () => {
  missing = 404
  window.history.replaceState({}, '', '/postgres/database/configuration')
  await render()
  expect(text()).toContain('This database was not found in alpha')
  expect(text()).not.toContain('orders')
  await click('Open in gamma')
  expect(selectTenant).toHaveBeenLastCalledWith('gamma')
  expect(window.location.pathname).toBe('/postgres/database/configuration')
})

it('treats a malformed ID as a missing page, and a finished deletion as a deletion', async () => {
  missing = 400
  window.history.replaceState({}, '', '/postgres/database')
  await render()
  expect(text()).toContain('This database was not found in alpha')
  missing = undefined
  cluster.lifecycle = 'Deleting'
  await click('PostgreSQL databases')
  await click('orders')
  expect(text()).toContain('This database is being deleted.')
  await section('Credentials')
  expect(text()).toContain('Credentials are available only while the database is active.')
  missing = 404
  await click('Refresh database')
  expect(text()).toContain('This database was deleted')
  expect(text()).not.toContain('Open in gamma')
})
