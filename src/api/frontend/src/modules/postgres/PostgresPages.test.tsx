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
import type { ResourceDeletionConnections } from '../../data/resourceDeletion'
import type { PostgresUpdateInput } from './types'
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
const kept = {
  lifecycle: 'Deleting',
  deletionRequestedAtUtc: '2026-01-01T00:00:00Z',
  deletionDeadlineUtc: '2099-01-01T00:00:00Z',
} as const
let root: Root
let container: HTMLDivElement
let cluster: PostgresCluster
let failUpdate: boolean
let conflictUpdate: boolean
let acceptedWithoutRefresh: boolean
let failDetails: boolean
let missing: number | undefined
let pendingReveal: Promise<Response> | undefined
let deletion: ResourceDeletionConnections
let deletionRefusal:
  | {
      status: number
      code: string
      title: string
      resources?: object[]
      hiddenResourceCount?: number
    }
  | undefined
/** Answers a restore or an erasure. */
let endRetention: (operation: string) => Promise<Response>
let failConnections: boolean
let storageProfiles: {
  id: string
  technicalName: string
  displayName: string
  isDefault: boolean
}[]
let observation: Record<string, unknown>
let refusal: object | undefined
let sizeLimits: { minSizeGb: number | null; maxSizeGb: number | null } | undefined
/** Answers the reads of the pods in place of `observation`. */
let observationAnswer: (() => Promise<Response>) | undefined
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
  storageProfiles = [
    { id: 'disk', technicalName: 'standard-disk', displayName: 'Standard disk', isDefault: true },
  ]
  observation = { kind: 'Unavailable', reason: 'Unsupported' }
  refusal = undefined
  deletion = { confirmation: null, visible: [], hiddenCount: 0 }
  deletionRefusal = undefined
  endRetention = (operation) => {
    const revision = cluster.revision + 1
    cluster =
      operation === 'restore'
        ? { ...structuredClone(initial), revision }
        : { ...cluster, revision, deletionDeadlineUtc: new Date().toISOString() }
    return json({
      id: cluster.id,
      placement: cluster.placement,
      ...(operation === 'restore' && { lostConnections: { visible: [], hiddenCount: 0 } }),
    })
  }
  failConnections = false
  sizeLimits = undefined
  observationAnswer = undefined
  requests.reset()
  fetchMock.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    if (url.pathname.endsWith('/supported-versions')) return json({ from: 16, to: 17 })
    // Whoever acted in the activity is named after the members of the tenant.
    if (url.pathname.endsWith('/members')) return json([])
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
        retentionDays: 365,
      })
    if (url.pathname.endsWith('/connection-string'))
      return (
        pendingReveal ??
        json({
          username: 'postgres',
          password: 'ephemeral-password',
          connectionString: 'ephemeral-credential',
        })
      )
    if (url.pathname.endsWith('/password'))
      return json({ id: cluster.id, placement: cluster.placement })
    if (url.pathname.endsWith('/postgres/')) {
      if (init?.method !== 'POST') return json(paged([cluster]))
      return refusal
        ? Promise.resolve(new Response(JSON.stringify(refusal), { status: 422 }))
        : json({ id: cluster.id, placement: cluster.placement })
    }
    if (url.pathname.endsWith('/postgres/orders/deletion'))
      return failConnections
        ? Promise.resolve(new Response('Connections unavailable', { status: 503 }))
        : json(deletion)
    if (url.pathname.endsWith('/postgres/orders') && init?.method === 'DELETE') {
      if (deletionRefusal)
        return Promise.resolve(
          new Response(JSON.stringify(deletionRefusal), { status: deletionRefusal.status }),
        )
      cluster = { ...cluster, ...kept, revision: cluster.revision + 1 }
      return json({ id: cluster.id, placement: cluster.placement })
    }
    const operation = /\/postgres\/orders\/(restore|erase)$/.exec(url.pathname)?.[1]
    if (operation && init?.method === 'POST') return endRetention(operation)
    if (url.pathname.endsWith('/postgres/orders') && init?.method === 'PUT') {
      if (refusal) return Promise.resolve(new Response(JSON.stringify(refusal), { status: 409 }))
      if (conflictUpdate) {
        cluster = { ...cluster, revision: 2, spec: { ...cluster.spec, instances: 3 } }
        return Promise.resolve(
          new Response(
            JSON.stringify({ code: 'postgres.revision-changed', title: 'Configuration changed' }),
            { status: 412 },
          ),
        )
      }
      if (failUpdate)
        return Promise.resolve(
          new Response(
            JSON.stringify({
              title: 'Validation failed',
              errors: { StorageSizeGb: ['Cannot shrink storage.'] },
            }),
            { status: 400 },
          ),
        )
      const { storage, instances, replicationMode } = JSON.parse(
        init.body as string,
      ) as PostgresUpdateInput
      cluster = {
        ...cluster,
        revision: cluster.revision + 1,
        spec: {
          ...cluster.spec,
          ...(storage && { storage: storage.sizeGb }),
          ...(instances && { instances }),
          ...(replicationMode && { replicationMode }),
        },
      }
      if (acceptedWithoutRefresh) failDetails = true
      return json({ id: cluster.id, placement: cluster.placement })
    }
    if (url.pathname.endsWith('/postgres/database')) {
      if (missing) return Promise.resolve(new Response('{}', { status: missing }))
      if (failDetails)
        return Promise.resolve(new Response('Metadata refresh unavailable', { status: 503 }))
      return pendingDetails ?? json(cluster)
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
    if (url.pathname.endsWith('/cluster')) return json(openCluster)
    if (url.pathname.endsWith('/compute-profiles/available'))
      return json([
        {
          id: 'small',
          technicalName: 'small-profile',
          displayName: 'Small',
          isDefault: true,
          resources: { requests: { cpuMillis: 100, memoryMi: 128 } },
        },
        {
          id: 'large',
          technicalName: 'large-profile',
          displayName: 'Large',
          isDefault: false,
          resources: { requests: { cpuMillis: 1000, memoryMi: 2048 } },
        },
      ])
    if (url.pathname.endsWith('/storage-profiles'))
      return json(storageProfiles.map((profile) => ({ ...profile, sizeLimits })))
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
      return (
        observationAnswer?.() ??
        json({
          deploymentId: cluster.placement.deploymentId,
          deploymentRevision: cluster.placement.deploymentRevision,
          desiredGeneration: cluster.placement.desiredGeneration,
          checkedAtUtc: new Date().toISOString(),
          observation,
        })
      )
    if (url.pathname.endsWith('/resource-connections/endpoints'))
      return json({
        availability: 'Supported',
        endpoints: [],
        topology: { status: 'NotEvaluated', reasons: [] },
      })
    if (url.pathname.endsWith('/retry')) return json({})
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
const choose = (title: string) =>
  act(async () =>
    [...container.querySelectorAll<HTMLInputElement>('input[type=radio]')]
      .find((input) => input.closest('label')!.querySelector('strong')!.textContent === title)!
      .click(),
  )
/** Opens or closes a part of the page that shows its content on demand. */
const toggle = (title: string) =>
  act(async () =>
    [...container.querySelectorAll('summary')]
      .find((summary) => summary.querySelector('h2')?.textContent === title)!
      .click(),
  )
const created = () =>
  JSON.parse(fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')![1]!.body as string)
async function open() {
  await render()
  await click('orders')
}

it('registers typed resource routing, pages the catalog and discovers PostgreSQL choices', async () => {
  await render()
  await click('New database')
  const first = ['Name', 'Resource group', 'Storage per instance (GiB)', 'Compute profile']
  expect(requiredLabels(container)).toEqual(first)
  expect(text()).toContain(
    'Defaults: PostgreSQL 17, asynchronous replication, Production scope, Standard disk, a generated password.',
  )
  await toggle('More settings')
  await choose('Set my own password')
  expect(requiredLabels(container)).toEqual([
    ...first,
    'Version',
    'Isolation scope',
    'Storage profile',
    'Instances',
    'Database password',
  ])
  expect(field('Isolation scope').value).toBe('scope')
  for (const call of fetchMock.mock.calls.filter(([url]) =>
    /compute-profiles|storage-profiles/.test(String(url)),
  )) {
    expect(new URL(String(call[0])).searchParams.get('resourceType')).toBe('pole/postgresql')
    expect(call[1]?.headers).toEqual(
      expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'alpha' }),
    )
  }
  await fill('Name', 'new-database')
  await fill('Database password', 'write-only-test-value')
  expect(stored()).not.toContain('write-only-test-value')
  await click('PostgreSQL databases')
  expect(dialog()).toContain('Your changes in New database will be lost.')
  await click('Cancel')
  expect(field('Name').value).toBe('new-database')
  await click('PostgreSQL databases')
  await click('Discard and continue')
  await click('New database')
  expect(field('Name').value).toBe('')
  await toggle('More settings')
  await choose('Set my own password')
  expect(field('Database password').value).toBe('')
})

it('creates a database from its name alone, with a new password that is kept nowhere', async () => {
  await render()
  await click('New database')
  await fill('Name', 'orders')
  expect(text()).toContain('generated; you can see it on the page of the database')
  await submit('Name')
  const { password, ...input } = created()
  expect(input).toEqual({
    name: 'orders',
    resourceGroup: 'Applications',
    version: 17,
    instances: 1,
    replicationMode: 'Asynchronous',
    placement: { isolationScope: 'Production', computeProfile: 'small-profile' },
    storage: { sizeGb: 10, profile: 'standard-disk' },
  })
  expect(password).toMatch(/^[A-Za-z0-9]{24}$/)
  expect(stored()).not.toContain(password)
  expect(window.location.href).not.toContain(password)
  expect(container.innerHTML).not.toContain(password)
  expect(
    JSON.stringify(
      querySession.client
        .getQueryCache()
        .getAll()
        .map((query) => query.state),
    ),
  ).not.toContain(password)
})

it('checks the name before it sends the database', async () => {
  await render()
  await click('New database')
  for (const refused of ['Orders DB', 'orders-', 'a'.repeat(31)]) {
    await fill('Name', refused)
    await submit('Name')
    expect(text()).toContain('Name: Up to 30 lowercase letters, digits or hyphens.')
  }
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  await fill('Name', 'orders-db')
  await submit('Name')
  expect(created().name).toBe('orders-db')
})

it('sets both values of a reliability choice and keeps every other combination possible', async () => {
  const selected = () =>
    container.querySelector('[aria-label="Reliability"] .is-selected strong')?.textContent
  await render()
  await click('New database')
  await fill('Name', 'metadata-host')
  await toggle('More settings')
  expect(selected()).toBe('One instance')
  await choose('High availability')
  expect(field('Instances').value).toBe('3')
  expect(field('Replication mode').value).toBe('SynchronousHa')
  expect(text()).toContain('3 with 10 GiB each, 30 GiB in total')
  await fill('Instances', '2')
  expect(selected()).toBe('Custom')
  await submit('Name')
  expect(text()).toContain('Synchronous HA needs at least three instances.')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  await fill('Instances', '5')
  await submit('Name')
  expect(created()).toMatchObject({ instances: 5, replicationMode: 'SynchronousHa' })
})

it('opens the settings that need a choice and asks for it at the field', async () => {
  storageProfiles = [
    { id: 'disk', technicalName: 'standard-disk', displayName: 'Standard disk', isDefault: false },
    { id: 'fast', technicalName: 'fast-disk', displayName: 'Fast disk', isDefault: false },
  ]
  await render()
  await click('New database')
  await fill('Name', 'orders')
  expect(field('Storage profile').value).toBe('')
  expect(text()).toContain('There is no default. Select one.')
  // The user may close them; an attempt to create opens them again.
  await toggle('More settings')
  expect(text()).not.toContain('There is no default. Select one.')
  await submit('Name')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  await fill('Storage profile', 'fast')
  await submit('Name')
  expect(created().storage.profile).toBe('fast-disk')
})

it.each([
  [{ minSizeGb: null, maxSizeGb: null }, 10, 'At least 1 GiB.'],
  [{ minSizeGb: 20, maxSizeGb: null }, 20, 'At least 20 GiB.'],
  [{ minSizeGb: null, maxSizeGb: 5 }, 5, 'From 1 to 5 GiB.'],
  [{ minSizeGb: 2, maxSizeGb: 500 }, 10, 'From 2 to 500 GiB.'],
])('starts with a size that the storage profile allows: %j', async (limits, size, hint) => {
  sizeLimits = limits
  await render()
  await click('New database')
  await fill('Name', 'orders')
  expect(text()).toContain(hint)
  await submit('Name')
  expect(created().storage.sizeGb).toBe(size)
})

it('rereads the choices after a refusal and keeps the draft', async () => {
  storageProfiles.push({
    id: 'fast',
    technicalName: 'fast-disk',
    displayName: 'Fast disk',
    isDefault: false,
  })
  refusal = {
    code: 'postgres.reference-unavailable',
    title: 'The database refers to something that is not available.',
    field: 'storage.profile',
    name: 'fast-disk',
  }
  await render()
  await click('New database')
  await fill('Name', 'orders')
  await toggle('More settings')
  await fill('Storage profile', 'fast')
  expect(text()).not.toContain('Refresh choices')
  // The refused field is shown, also when the user has closed the settings around it.
  await toggle('More settings')
  await submit('Name')
  expect(field('Storage profile').closest('label')!.textContent).toContain(
    'This choice is not available any more. Select another one.',
  )
  storageProfiles.pop()
  await click('Refresh choices')
  expect(field('Name').value).toBe('orders')
  expect(text()).toContain('The selected storage profile is no longer available.')
})

it('says at the field which quota refused the database', async () => {
  refusal = {
    code: 'quotas.reservation.exceeded',
    title: 'Quota exceeded',
    quota: 'MemoryMi',
    limit: 1024,
    requested: 2048,
  }
  await render()
  await click('New database')
  await fill('Name', 'orders')
  await submit('Name')
  expect(field('Compute profile').closest('label')!.textContent).toContain(
    'This needs 2048 MiB. The tenant quota for memory is 1024 MiB',
  )
  expect(field('Name').value).toBe('orders')
})

it('explains a refused storage of several instances until the numbers change', async () => {
  refusal = {
    code: 'quotas.reservation.exceeded',
    title: 'Quota exceeded',
    quota: 'StorageGb',
    limit: 30,
    requested: 36,
  }
  await render()
  await click('New database')
  await fill('Name', 'orders')
  await choose('High availability')
  await fill('Storage per instance (GiB)', '12')
  await submit('Name')
  const storage = () => field('Storage per instance (GiB)').closest('label')!.textContent
  expect(storage()).toContain('This needs 36 GiB. The tenant quota for storage is 30 GiB')
  expect(storage()).toContain('3 instances with 12 GiB each need 36 GiB.')
  await fill('Storage per instance (GiB)', '10')
  expect(storage()).not.toContain('instances with')
})

it('says at the storage that more instances need more disks', async () => {
  await open()
  await section('Configuration')
  await fill('Instances', '3')
  refusal = {
    code: 'quotas.reservation.exceeded',
    title: 'Quota exceeded',
    quota: 'StorageGb',
    limit: 2,
    requested: 2,
  }
  await submit('Instances')
  const storage = () => field('Storage per instance (GiB)').closest('label')!.textContent
  expect(storage()).toContain(
    'This needs 2 GiB more than now. The tenant quota for storage is 2 GiB',
  )
  expect(storage()).toContain('Each new instance needs its own disk of 1 GiB.')
  expect(field('Instances').value).toBe('3')
  await fill('Instances', '2')
  expect(storage()).not.toContain('Each new instance')
})

it('says how much more a refused change needs', async () => {
  await open()
  await section('Configuration')
  await fill('Instances', '2')
  refusal = {
    code: 'quotas.reservation.exceeded',
    title: 'Quota exceeded',
    quota: 'WorkloadInstances',
    limit: 5,
    requested: 1,
  }
  await submit('Instances')
  expect(field('Instances').closest('label')!.textContent).toContain(
    'This needs 1 instance more than now. The tenant quota for instances is 5 instances',
  )
  expect(field('Instances').value).toBe('2')
})

it('saves synchronous HA explicitly and preserves it in a conflicting draft', async () => {
  await open()
  await section('Configuration')
  await fill('Replication mode', 'SynchronousHa')
  await fill('Instances', '3')
  cluster = { ...cluster, revision: 2, spec: { ...cluster.spec, storage: 5 } }
  await reread()
  expect(field('Replication mode').value).toBe('SynchronousHa')
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Replication mode').value).toBe('SynchronousHa')
  await submit('Instances')
  const saved = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(saved[1]!.headers).toMatchObject({ 'If-Match': '"database.2"' })
  expect(JSON.parse(saved[1]!.body as string)).toEqual({
    instances: 3,
    replicationMode: 'SynchronousHa',
  })
})

it('preserves configuration drafts through sections and refresh, confirms leaving them and maps field errors', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  await section('Overview')
  await reread()
  await section('Configuration')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  await click('PostgreSQL databases')
  expect(dialog()).toContain('Your changes in orders will be lost.')
  await click('Cancel')
  failUpdate = true
  await submit('Instances')
  expect(text()).toContain('Cannot shrink storage.')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  failUpdate = false
  await submit('Instances')
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(put[1]!.headers).toMatchObject({ 'If-Match': '"database.1"' })
  expect(JSON.parse(put[1]!.body as string)).toEqual({ storage: { sizeGb: 2 } })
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
  expect(text()).not.toContain('More actions')
  await section('Configuration')
  expect(text()).toContain('Database configuration is read-only.')
  await section('Credentials')
  await click('Show credentials')
  expect(text()).toContain('ephemeral-credential')
  expect(text()).toContain('Rotate password')
})

it('clears revealed values on section change, role downgrade and tenant change', async () => {
  await open()
  await section('Credentials')
  await click('Show credentials')
  expect(text()).toContain('ephemeral-credential')
  expect(stored()).not.toContain('ephemeral-credential')
  await section('Overview')
  expect(text()).not.toMatch(/ephemeral|late-/)
  await section('Credentials')
  expect(text()).not.toMatch(/ephemeral|late-/)
  await click('Show credentials')
  await render('Viewer')
  expect(text()).not.toMatch(/ephemeral|late-/)
  expect(text()).not.toContain('More actions')
  expect(
    fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/connection-string')),
  ).toHaveLength(2)
  await render('Owner', 'beta')
  expect(text()).not.toMatch(/ephemeral|late-/)
})

it('shows the database activity and keeps a revealed connection string out of it', async () => {
  await open()
  await section('Activity')
  const history = () =>
    fetchMock.mock.calls
      .map(([url]) => new URL(String(url), 'http://localhost'))
      .filter((url) => url.pathname.endsWith('/audit-records/resource'))
  expect(text()).toContain('ada changed the instances from 1 to 3')
  expect(history().at(-1)?.searchParams.get('resourceType')).toBe('pole/postgresql')
  expect(history().at(-1)?.searchParams.get('resourceId')).toBe(cluster.id)
  await section('Credentials')
  await click('Show credentials')
  expect(text()).toContain('ephemeral-credential')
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
  await click('Show credentials')
  const call = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/connection-string'))!
  await act(async () => {
    window.dispatchEvent(new Event('blur'))
    resolve(
      new Response(
        JSON.stringify({
          username: 'postgres',
          password: 'late-password',
          connectionString: 'late-secret',
        }),
      ),
    )
  })
  expect((call[1]?.signal as AbortSignal).aborted).toBe(true)
  expect(text()).not.toMatch(/ephemeral|late-/)
})

it('keeps credentials unavailable until the current generation is applied', async () => {
  cluster.placement.observedGeneration = 0
  await open()
  await section('Credentials')
  const reveal = [...container.querySelectorAll<HTMLButtonElement>('button')].find(
    (element) => element.textContent === 'Show credentials',
  )!
  expect(reveal.disabled).toBe(true)
})

it('polls the actual wire pending state without claiming readiness', async () => {
  cluster.placement.status = 'Pending'
  cluster.placement.observedGeneration = 0
  const interval = vi.spyOn(window, 'setInterval')
  await open()
  expect(interval).toHaveBeenCalledWith(expect.any(Function), 2500)
  expect(status()).toBe('ordersCreating')
  interval.mockRestore()
})

const deletions = () =>
  fetchMock.mock.calls
    .filter(([, init]) => init?.method === 'DELETE')
    .map(([url, init]) => ({ url: new URL(String(url)), headers: init?.headers }))
const chooseDeletion = async () => {
  await click('More actions')
  await click('Delete database')
}
const deletionButton = () =>
  [...container.querySelectorAll<HTMLButtonElement>('dialog button')].find(
    (item) => item.textContent === 'Delete database',
  )!
const confirmDeletion = async () => {
  expect(deletionButton().disabled).toBe(false)
  await act(async () => deletionButton().click())
}
const connection = (name: string) => ({
  id: `${name}-id`,
  name,
  source: { resourceType: 'pole/web-service', resourceId: 'web', name: 'checkout' },
  destination: { resourceType: 'pole/postgresql', resourceId: 'database', name: 'orders' },
})

it('confirms deletion before issuing a tenant-scoped mutation', async () => {
  await open()
  await chooseDeletion()
  expect(dialog()).toContain('It has no connections.')
  expect(deletions()).toEqual([])
  await click('Cancel')
  await chooseDeletion()
  await confirmDeletion()
  const [sent] = deletions()
  expect(sent.url.pathname).toMatch(/\/postgres\/orders$/)
  expect(sent.url.search).toBe('')
  expect(sent.headers).toMatchObject({
    Authorization: 'Bearer token',
    'X-Pole-Tenant-ID': 'alpha',
    'If-Match': '"database.1"',
  })
  expect(text()).toContain('A restore brings back the same data, password and address')
})

it('confirms the connections on the screen, and shows the new list when they changed', async () => {
  deletion = { confirmation: 'first', visible: [connection('orders-data')], hiddenCount: 2 }
  await open()
  await chooseDeletion()
  expect(dialog()).toContain('orders-data · checkout → orders')
  expect(dialog()).toContain('and 2 connections in groups you cannot see.')

  deletionRefusal = {
    status: 409,
    code: 'postgres.connections-not-confirmed',
    title: 'The connections changed',
  }
  deletion = { confirmation: 'second', visible: [connection('reports')], hiddenCount: 0 }
  await confirmDeletion()
  expect(dialog()).toContain('The connections changed')
  expect(dialog()).toContain('reports · checkout → orders')

  deletionRefusal = undefined
  await confirmDeletion()
  expect(deletions().map((item) => item.url.searchParams.get('confirmedConnections'))).toEqual([
    'first',
    'second',
  ])
  expect(container.querySelector('dialog')).toBeNull()
})

it('deletes a database that changed only after the user confirms its current revision', async () => {
  await open()
  await chooseDeletion()
  cluster = { ...cluster, revision: 2 }
  deletionRefusal = {
    status: 412,
    code: 'postgres.revision-changed',
    title: 'PostgreSQL cluster changed after you read it',
  }
  await confirmDeletion()
  expect(dialog()).toContain('PostgreSQL cluster changed after you read it')
  deletionRefusal = undefined
  await confirmDeletion()
  expect(deletions().map((item) => item.headers)).toEqual([
    expect.objectContaining({ 'If-Match': '"database.1"' }),
    expect.objectContaining({ 'If-Match': '"database.2"' }),
  ])
})

it('says why the connections cannot be read and tries again before it offers the deletion', async () => {
  failConnections = true
  await open()
  await chooseDeletion()
  expect(dialog()).toContain('Unable to load its connections.')
  expect(deletionButton().disabled).toBe(true)
  failConnections = false
  await click('Retry connections')
  expect(dialog()).toContain('It has no connections.')
  expect(deletionButton().disabled).toBe(false)
})

it('says in the open question why a deletion was refused', async () => {
  await open()
  deletionRefusal = {
    status: 409,
    code: 'postgres.managed-database-dependency',
    title: 'In use',
    resources: [{ resourceType: 'pole/seaweedfs', resourceId: 'files', name: 'media' }],
    hiddenResourceCount: 1,
  }
  await chooseDeletion()
  await confirmDeletion()
  // The page behind an open dialog cannot be read.
  expect(container.querySelector('dialog [role=alert]')?.textContent).toBe(
    'In usemediaand 1 resource in groups you cannot see.',
  )
  expect(container.querySelectorAll('[role=alert]')).toHaveLength(1)
  await click('Cancel')
  expect(container.querySelector('[role=alert]')).toBeNull()
})

it('says at the profile that it is not available any more', async () => {
  await open()
  await section('Configuration')
  await fill('Compute profile', 'large')
  refusal = {
    code: 'postgres.reference-unavailable',
    title: 'Not available',
    field: 'placement.computeProfile',
    name: 'large-profile',
  }
  await submit('Instances')
  expect(field('Compute profile').closest('label')!.textContent).toContain(
    'This choice is not available any more. Select another one.',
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
  expect(text()).not.toContain('More actions')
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
  await reread()
  expect(field('Instances').value).toBe('1')
  expect(text()).toContain('The server configuration changed since revision 1')
  await submit('Instances')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Instances').value).toBe('3')
  expect(field('Storage per instance (GiB)').value).toBe('10')
  expect(field('Compute profile').value).toBe('large')
  await submit('Instances')
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(put[1]!.headers).toMatchObject({ 'If-Match': '"database.2"' })
  expect(JSON.parse(put[1]!.body as string)).toEqual({
    placement: { computeProfile: 'large-profile' },
  })
})

it('offers only other profiles, because the server changes nothing for the current one', async () => {
  await open()
  await section('Configuration')
  const options = [...field('Compute profile').querySelectorAll('option')]
  expect(options.map((option) => option.textContent)).toEqual(['Keep current · Small', 'Large'])
})

it('has nothing left to save when somebody else chose the same profile', async () => {
  await open()
  await section('Configuration')
  await fill('Compute profile', 'large')
  const { compute } = cluster.placement
  cluster = {
    ...cluster,
    revision: 2,
    placement: {
      ...cluster.placement,
      compute: { ...compute, displayName: 'Large', profile: { computeProfileId: 'large' } },
    },
  }
  await reread()
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Compute profile').value).toBe('')
  const save = [...container.querySelectorAll('button')].find(
    (item) => item.textContent === 'Save changes',
  )!
  expect(save.disabled).toBe(true)
  expect(text()).not.toContain('The server configuration changed since revision')
})

it('discards a conflicting draft in favor of the current server revision', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  cluster = { ...cluster, revision: 2, spec: { ...cluster.spec, instances: 3, storage: 10 } }
  await reread()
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
  await submit('Instances')
  expect(text()).toContain('The server configuration changed since revision 1')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  conflictUpdate = false
  await click('Review and reapply draft')
  await click('Reapply changes')
  expect(field('Instances').value).toBe('3')
  await submit('Instances')
  const puts = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
  expect(puts.map(([, init]) => (init!.headers as Record<string, string>)['If-Match'])).toEqual([
    '"database.1"',
    '"database.2"',
  ])
  expect(JSON.parse(puts[1]![1]!.body as string)).toEqual({ storage: { sizeGb: 2 } })
})

it('preserves its draft on token renewal and sends the current credential', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  const before = fetchMock.mock.calls.length
  await render('Owner', 'alpha', 'renewed-token')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  await reread()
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
  // The answer comes later, so nothing waits for it here.
  await act(async () => {
    void querySession.client.refetchQueries({ type: 'active' })
  })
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
  expect(text()).toContain('Running now')
  expect(status()).toBe('ordersDeployed')
  interval.mockRestore()
})

it('keeps passwords and revealed connections outside both query and mutation caches', async () => {
  await render()
  await click('New database')
  await fill('Name', 'new-database')
  await toggle('More settings')
  await choose('Set my own password')
  await fill('Database password', 'write-only-test-value')
  await submit('Name')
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
  await click('Show credentials')
  expect(text()).toContain('ephemeral-credential')
  expect(cache()).not.toContain('ephemeral-credential')
  expect(querySession.client.getMutationCache().getAll()).toHaveLength(0)
})

it('keeps an accepted write distinct from a failed refresh and blocks duplicate saves', async () => {
  await open()
  await section('Configuration')
  await fill('Storage per instance (GiB)', '2')
  acceptedWithoutRefresh = true
  await submit('Instances')
  expect(text()).toContain('Configuration was accepted. The page is loading its new revision.')
  expect(text()).toContain('Metadata refresh unavailable')
  expect(
    [...container.querySelectorAll<HTMLButtonElement>('button')].find(
      (button) => visible(button) && button.textContent === 'Save changes',
    )!.disabled,
  ).toBe(true)
  await submit('Instances')
  expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')).toHaveLength(1)
  failDetails = false
  await click('Try again')
  expect(field('Storage per instance (GiB)').value).toBe('2')
  expect(text()).not.toContain('Configuration was accepted.')
})

it('shows the deployment status once, and the state of the resource only when it is unusual', async () => {
  await open()
  expect(status()).toBe('ordersDeployed')
  expect(text()).toContain('Running now')
  const badges = () => [...container.querySelectorAll('.status')].map((badge) => badge.textContent)
  expect(badges().filter((badge) => badge === 'Deployed')).toHaveLength(1)
  expect(badges()).not.toContain('Active')
  cluster = {
    ...cluster,
    lifecycle: 'Purging',
    placement: {
      ...cluster.placement,
      status: 'Reconciling',
      desiredGeneration: 2,
      desiredOperation: 'Delete',
    },
  }
  await reread()
  expect(status()).toBe('ordersDeleting')
})

it('replaces the creation page with the page of the new database', async () => {
  await render()
  await click('New database')
  await fill('Name', 'orders')
  const entries = window.history.length
  await submit('Name')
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
  Object.assign(cluster, kept)
  await click('PostgreSQL databases')
  await click('orders')
  expect(text()).toContain('Kept until')
  await section('Credentials')
  expect(text()).toContain('Credentials are available only while the database is active.')
  missing = 404
  await reread()
  expect(text()).toContain('This database was deleted')
  expect(text()).not.toContain('Open in gamma')
})

const pod = (name: string, changes: object = {}) => ({
  name,
  phase: 'Running',
  ready: true,
  currentGeneration: true,
  restartCount: 0,
  reasons: [],
  ...changes,
})
const seen = (pods: ReturnType<typeof pod>[], desiredReplicas = pods.length) => {
  const ready = pods.filter((item) => item.ready).length
  return {
    kind: 'Observed',
    ready: ready === desiredReplicas,
    rolloutCurrent: true,
    desiredReplicas,
    currentReplicas: pods.length,
    updatedReplicas: pods.length,
    readyReplicas: ready,
    availableReplicas: ready,
    podsTruncated: false,
    pods,
    events: [],
    eventsUnavailableReason: null,
  }
}

it('says Ready in every section only while the pods are observed ready', async () => {
  observation = seen([pod('orders-1')])
  await open()
  expect(status()).toBe('ordersReady')
  await section('Configuration')
  expect(status()).toBe('ordersReady')
  observation = seen([
    pod('orders-1', { ready: false, reasons: ['CrashLoopBackOff'], restartCount: 4 }),
  ])
  await reread()
  expect(status()).toBe('ordersNot ready')
  observation = seen([pod('orders-1', { ready: false, reasons: ['ContainerCreating'] })])
  await reread()
  expect(status()).toBe('ordersStarting')
  observation = { kind: 'Unavailable', reason: 'Timeout' }
  await reread()
  expect(status()).toBe('ordersDeployed')
})

it('does not trust the earlier pods while it repeats a failed read', async () => {
  observation = seen([pod('orders-1')])
  await open()
  expect(status()).toBe('ordersReady')
  observationAnswer = () => Promise.resolve(new Response('{}', { status: 503 }))
  await reread()
  expect(status()).toBe('ordersDeployed')
  observationAnswer = () => new Promise(() => {})
  await act(async () => {
    void querySession.client.refetchQueries({ type: 'active' })
  })
  expect(status()).toBe('ordersDeployed')
})

it('shows the instances, also those that do not exist yet, and why one is not ready', async () => {
  observation = seen(
    [pod('orders-1'), pod('orders-2', { ready: false, reasons: ['Unschedulable'] })],
    3,
  )
  await open()
  const tiles = [...container.querySelectorAll('.instance-tile')].map((tile) => tile.textContent)
  expect(tiles).toEqual([
    'Instance 1Ready',
    'Instance 2Not readyUnschedulable',
    'Instance 3Not started',
  ])
})

it('shows the address, and the user and the password only after a click', async () => {
  await open()
  expect(text()).toContain('orders.internal')
  expect(text()).toContain('5432')
  expect(text()).not.toContain('ephemeral')
  await click('Show credentials')
  expect(text()).toContain('ephemeral-password')
  expect(text()).toContain('ephemeral-credential')
  await click('Hide credentials')
  expect(text()).not.toContain('ephemeral')
  // Another password may come with a newer generation.
  await click('Show credentials')
  Object.assign(cluster.placement, { desiredGeneration: 2, status: 'Pending' })
  await reread()
  expect(text()).not.toContain('ephemeral')
  expect(text()).toContain('can be shown again when the current change is deployed')
})

it('reads names and endpoints only for open deployment details', async () => {
  const reads = () =>
    fetchMock.mock.calls.filter(([url]) =>
      /isolation-scopes|storage-profiles|resource-connections/.test(String(url)),
    ).length
  await open()
  expect(reads()).toBe(0)
  await toggle('Deployment details')
  expect(reads()).toBe(3)
  expect(text()).toContain('Production')
  expect(text()).toContain('Standard disk')
  expect(text()).toContain('1 of 1 applied')
})

it('shows the last changes only to a reader of the activity', async () => {
  await open()
  const recent = fetchMock.mock.calls
    .map(([url]) => new URL(String(url), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/audit-records/resource'))
  expect(recent.map((url) => url.searchParams.get('pageSize'))).toEqual(['3'])
  expect(text()).toContain('ada changed the instances from 1 to 3')
})

it('names the resource group of each database in the list', async () => {
  await render()
  expect(container.querySelector('[data-testid="resource-row-database"]')?.textContent).toContain(
    'Applications',
  )
})

const sentTo = (operation: string) =>
  fetchMock.mock.calls
    .filter(([url]) => String(url).endsWith(`/postgres/orders/${operation}`))
    .map(([, init]) => [init?.method, new Headers(init?.headers).get('If-Match')])
const offers = (name: string) =>
  [...container.querySelectorAll('button')].some((button) => button.textContent === name)
const noPods = () => seen([], 0)

it('keeps a deleted database with its data and restores it at the version on the screen', async () => {
  Object.assign(cluster, kept, { revision: 2 })
  observation = noPods()
  await open()
  expect(status()).toBe('ordersDeleted')
  expect(text()).toContain('Nobody can reach it. After the date above')
  expect(text()).toContain('What is kept')
  expect(text()).not.toContain('Running now')
  expect(text()).not.toContain('orders.internal')
  expect(text()).not.toContain('More actions')

  await click('Restore database')
  expect(sentTo('restore')).toEqual([['POST', '"database.2"']])
  expect(offers('Restore database')).toBe(false)
  expect(text()).toContain('orders.internal')
})

it.each([
  [
    'the cluster has not accepted the stop',
    () => Object.assign(cluster.placement, { status: 'Pending', desiredGeneration: 2 }),
    'ordersDeletedStopping',
    'While its cluster is disabled or cannot be reached, it can go on running.',
  ],
  [
    'an instance still runs, although the deployment is applied',
    () => (observation = seen([pod('orders-1')], 0)),
    'ordersDeletedStopping',
    'It stops only while all its instances are healthy',
  ],
  // vPole ends the open sessions of such a database for about a minute. The pods stay, and none is ready.
  [
    'no instance is ready, but the pods exist',
    () => (observation = seen([pod('orders-1', { ready: false })], 0)),
    'ordersDeletedStopping',
    'It stops only while all its instances are healthy',
  ],
  [
    'the pods cannot be read',
    () => (observation = { kind: 'Unavailable', reason: 'Timeout' }),
    'ordersDeleted',
    'vPole cannot see whether PostgreSQL has stopped',
  ],
  [
    'the pods are not read yet',
    () => (observationAnswer = () => new Promise(() => {})),
    'ordersDeleted',
    'vPole is checking whether PostgreSQL has stopped.',
  ],
])('does not call a deleted database stopped while %s', async (_, prepare, badges, reason) => {
  Object.assign(cluster, kept)
  observation = noPods()
  prepare()
  await open()
  expect(status()).toBe(badges)
  expect(text()).toContain(reason)
  expect(text()).not.toContain('Nobody can reach it.')
  expect(offers('Restore database')).toBe(true)
  expect(offers('Erase now')).toBe(true)
})

it('erases a database only after a question, and then offers nothing more', async () => {
  Object.assign(cluster, kept)
  await open()
  await click('Erase now')
  expect(dialog()).toContain('Erase orders now?')
  expect(sentTo('erase')).toEqual([])
  await click('Erase for good')
  expect(sentTo('erase')).toEqual([['POST', '"database.1"']])
  expect(text()).toContain('The time to restore this database is over.')
  expect(offers('Restore database')).toBe(false)
})

it('offers a restore and an erasure only to those who may do it', async () => {
  Object.assign(cluster, kept)
  await render('Viewer')
  await click('orders')
  expect(text()).toContain('Kept until')
  expect(offers('Restore database')).toBe(false)
  expect(offers('Erase now')).toBe(false)
})

it('says in the question what a deletion keeps', async () => {
  await open()
  await chooseDeletion()
  expect(dialog()).toContain('Its data is kept until the scheduled deletion time')
  await click('Cancel')
  cluster.lifecycle = 'Prepared'
  await reread()
  expect(text()).toContain('Configuration is pending.')
  await chooseDeletion()
  expect(dialog()).toContain('It is removed at once and cannot be restored.')
})
