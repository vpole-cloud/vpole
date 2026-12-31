// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect, type ComponentType } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useQuerySession, type QuerySession } from '../../data/querySession'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { deferred, jsonResponse, strictFetch } from '../../test/http'
import { inMenu } from '../../test/inMenu'
import { requiredLabels } from '../../test/requiredLabels'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { withoutTelemetry } from '../../test/telemetryFetch'
import type { ResourceDeploymentState, ResourceRegistration } from '../../api/types'
import { resourceGroupsModule } from '../platform/PlatformModules'
import type { WorkloadObservation } from '../operations/types'
import { GroupListPage } from './GroupListPage'
import { GroupPage } from './GroupPage'
import { NewGroupPage } from './NewGroupPage'
import { groupSections } from './pages'
import type { GroupConnectionDto, IsolationScope, ResourceGroup, RuntimeCell } from './types'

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
const provider = (id: string, type: string, label: string) => ({
  id,
  views: [
    {
      id,
      label: `${label} list`,
      path: `/${id}`,
      navigation: inMenu,
      component: () => <p>The list of {label}</p>,
      pages: {
        new: () => <p>New {label}</p>,
        resource: {
          component: () => <p>One {label}</p>,
          sections: [{ id: 'overview', label: 'Overview' }],
        },
      },
      access: 'tenant' as const,
    },
  ],
  resourceTypes: [{ id: type, label, viewId: id }],
})
const registry = createAppRegistry([
  {
    ...resourceGroupsModule,
    views: resourceGroupsModule.views.map((view) => ({
      ...view,
      component: observed(GroupListPage),
      pages: {
        new: observed(NewGroupPage),
        resource: { component: observed(GroupPage), sections: groupSections },
      },
    })),
  },
  provider('web-services', 'pole/web-service', 'Web service'),
  provider('postgres', 'pole/postgresql', 'PostgreSQL database'),
])

const group: ResourceGroup = {
  id: 'group',
  name: 'Applications',
  description: 'Production workloads',
  tags: ['production'],
  resourceCount: 2,
}
const deployment = (
  id: string,
  changes: Partial<ResourceDeploymentState> = {},
): ResourceDeploymentState => ({
  deploymentId: `${id}-deployment`,
  deploymentRevision: 1,
  isolationScopeId: 'default',
  desiredOperation: 'Apply',
  status: 'Applied',
  failureCode: null,
  desiredGeneration: 1,
  observedGeneration: 1,
  failedAttempts: 0,
  retryable: false,
  retryNotBeforeUtc: null,
  ...changes,
})
const registration = (
  id: string,
  type: string,
  state: ResourceDeploymentState | null = deployment(id),
): ResourceRegistration => ({
  registrationId: `${id}-registration`,
  resourceId: id,
  resourceTypeId: type,
  kind: null,
  displayName: id,
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z',
  deployment: state,
  keptUntilUtc: null,
})
const service = (id: string, state?: ResourceDeploymentState | null) =>
  registration(id, 'pole/web-service', state)
const database = (id: string, state?: ResourceDeploymentState | null) =>
  registration(id, 'pole/postgresql', state)
const connected = (resourceId: string, resourceType: string, resourceGroupId = 'group') => ({
  resourceId,
  resourceType,
  name: resourceId,
  resourceGroupId,
})
const connection = (changes: Partial<GroupConnectionDto> = {}): GroupConnectionDto => ({
  id: 'connection',
  name: 'orders',
  source: connected('checkout', 'pole/web-service'),
  destination: connected('orders', 'pole/postgresql'),
  status: 'Applied',
  failureCode: null,
  suspension: null,
  ...changes,
})
const ready: WorkloadObservation = {
  kind: 'Observed',
  ready: true,
  desiredReplicas: 1,
  readyReplicas: 1,
  pods: [],
  podsTruncated: false,
} as unknown as WorkloadObservation
const scope = (changes: Partial<IsolationScope> = {}): IsolationScope => ({
  id: 'default',
  resourceGroupId: 'group',
  name: 'default',
  isDefault: true,
  lifecycle: 'active',
  revision: 1,
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z',
  ...changes,
})
const cell = (scopeId: string, changes: Partial<RuntimeCell> = {}): RuntimeCell => ({
  id: `${scopeId}-cell`,
  isolationScopeId: scopeId,
  kubernetesNamespace: `pole-${scopeId}`,
  state: 'ready',
  failureCode: null,
  retryNotBeforeUtc: null,
  ...changes,
})

let container: HTMLDivElement
let root: Root
let groups: ResourceGroup[]
let resources: ResourceRegistration[]
let connections: GroupConnectionDto[]
let connectionTotal: number | undefined
let scopes: IsolationScope[]
let cells: RuntimeCell[]
let history: object[]
/** The observed generation and pods of a deployment; ready at the deployed generation when absent. */
let observations: Record<string, { generation?: number; observation: WorkloadObservation }>
/** The answer to a request in place of the usual one, by method and the end of its path. */
let refusals: Record<string, [status: number, body: object]>
const requests = strictFetch()
const fetchMock = requests.fetch
const paged = (items: readonly unknown[], url: URL, totalCount = items.length) => {
  const pageNumber = Number(url.searchParams.get('pageNumber') ?? 1)
  const pageSize = Number(url.searchParams.get('pageSize') ?? 8)
  return {
    items: items.slice((pageNumber - 1) * pageSize, pageNumber * pageSize),
    totalCount,
    pageNumber,
    pageSize,
  }
}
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
  window.history.replaceState({}, '', '/resource-groups')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  groups = [
    group,
    { ...group, id: 'second', name: 'Workers', resourceCount: 0 },
    { ...group, id: 'outside', name: 'Outside first page', resourceCount: 0 },
  ]
  resources = [service('checkout'), database('orders')]
  connections = [connection()]
  connectionTotal = undefined
  scopes = [scope()]
  cells = [cell('default')]
  history = []
  observations = {}
  refusals = {}
  requests.reset()
  fetchMock.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    const method = init?.method ?? 'GET'
    const path = url.pathname.replace('/api/v1', '')
    const refusal = refusals[`${method} ${path}`]
    if (refusal) return jsonResponse(refusal[1], refusal[0])
    const body = init?.body ? JSON.parse(String(init.body)) : {}
    if (path === '/resource-groups') {
      if (method === 'POST') {
        groups = [...groups, { ...group, ...body, id: 'created', resourceCount: 0 }]
        return jsonResponse(groups.at(-1), 201)
      }
      const search = (url.searchParams.get('search') ?? '').toLowerCase()
      return jsonResponse(
        paged(
          groups.filter((item) => item.name.toLowerCase().includes(search)),
          url,
        ),
      )
    }
    if (path === '/resource-deployments/observations')
      return jsonResponse(
        url.searchParams.getAll('deploymentId').map((deploymentId) => {
          const wanted = resources.find(
            (item) => item.deployment?.deploymentId === deploymentId,
          )?.deployment
          const answer = observations[deploymentId]
          return {
            deploymentId,
            deploymentRevision: 1,
            desiredGeneration: answer?.generation ?? wanted?.desiredGeneration ?? 1,
            checkedAtUtc: new Date().toISOString(),
            observation: answer?.observation ?? ready,
          }
        }),
      )
    if (path.endsWith('/members')) return jsonResponse([])
    if (path === '/audit-records/resource')
      return jsonResponse({ items: history, nextCursor: null, retentionDays: 365 })
    const [, id, part, child, action] = path.match(
      /^\/resource-groups\/([^/]+)(?:\/([^/]+))?(?:\/([^/]+))?(?:\/([^/]+))?$/,
    ) ?? [undefined, undefined]
    const found = groups.find((item) => item.id === id)
    if (!id) return requests.unhandled(input, init)
    if (!found) return jsonResponse({ title: 'Resource group not found' }, 404)
    const inside = id === 'group'
    if (part === 'resources') return jsonResponse(paged(inside ? resources : [], url))
    if (part === 'connections')
      return jsonResponse(paged(inside ? connections : [], url, connectionTotal))
    if (part === 'isolation-scopes') {
      if (method === 'POST') {
        scopes = [...scopes, scope({ id: 'new', name: body.name, isDefault: false })]
        return jsonResponse(scopes.at(-1), 201)
      }
      if (method === 'DELETE') {
        scopes = scopes.filter((item) => item.id !== child)
        return Promise.resolve(new Response(null, { status: 204 }))
      }
      return jsonResponse(scopes)
    }
    if (part === 'runtime-cells') {
      if (method === 'POST' && action === 'retry') {
        cells = cells.map((item) => (item.id === child ? { ...item, state: 'provisioning' } : item))
        return jsonResponse(
          cells.find((item) => item.id === child),
          202,
        )
      }
      return jsonResponse(cells)
    }
    if (method === 'PUT') {
      groups = groups.map((item) => (item.id === id ? { ...item, ...body } : item))
      return jsonResponse(groups.find((item) => item.id === id))
    }
    if (method === 'DELETE') {
      groups = groups.filter((item) => item.id !== id)
      return Promise.resolve(new Response(null, { status: 204 }))
    }
    return jsonResponse(found)
  })
  vi.stubGlobal('fetch', withTenantAccess(withoutTelemetry(fetchMock)))
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})
/** `null` renders a browser tab whose tenant the user lost. */
function render(
  active: string | null = 'alpha',
  role = 'Owner' as 'Owner' | 'Viewer',
  token = 'token',
) {
  const tenant = { id: active ?? '', name: active ?? '', role, isDefault: true }
  root.render(
    <TestAppShell
      registry={registry}
      api={{ baseUrl: 'http://localhost', token }}
      auth={{ userId: 'user', isPlatformAdmin: false, logout: () => {} }}
      tenants={{
        items: ['alpha', 'beta'].map((id) => ({ ...tenant, id, name: id })),
        activeTenant: active ? tenant : null,
        activeTenantId: active ?? 'lost',
        status: 'success',
        error: '',
        selectTenant: vi.fn(),
      }}
    />,
  )
}
const open = async (path: string, role: 'Owner' | 'Viewer' = 'Owner') => {
  window.history.replaceState({}, '', path)
  await act(async () => render('alpha', role))
}
const main = () => container.querySelector('#app-content')!
const dialog = () => container.querySelector('dialog')!
const heading = () => main().querySelector('h1')?.textContent
const visible = (element: Element) => !element.closest('[hidden]')
const action = (label: string, within: Element = container) =>
  [...within.querySelectorAll<HTMLButtonElement | HTMLAnchorElement>('button, a')].find(
    (item) =>
      visible(item) &&
      (item.getAttribute('aria-label') === label || item.textContent?.trim() === label),
  )
async function click(label: string, within: Element = main()) {
  await act(async () => {
    const node = action(label, within)
    expect(node, `Missing action: ${label}`).toBeTruthy()
    node!.click()
  })
}
const field = (label: string) =>
  [...container.querySelectorAll('label.field')]
    .filter(visible)
    .find((item) => item.querySelector('.field__label')?.textContent?.startsWith(label))!
    .querySelector<HTMLInputElement | HTMLTextAreaElement>('input, textarea')!
async function fill(label: string, value: string) {
  await act(async () => {
    const input = field(label)
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(input), 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
async function submit() {
  await act(async () => {
    ;[...main().querySelectorAll('form')]
      .find(visible)!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
  })
}
async function route(path: string) {
  await act(async () => {
    window.history.pushState({}, '', path)
    window.dispatchEvent(new PopStateEvent('popstate'))
  })
}
const address = () => window.location.pathname + window.location.search
const sent = (method: string, end: string) =>
  fetchMock.mock.calls.filter(
    ([url, init]) =>
      (init?.method ?? 'GET') === method &&
      new URL(String(url), 'http://localhost').pathname.endsWith(end),
  )
const observationReads = () => sent('GET', '/observations')
/** The tile of a resource on the map, as a screen reader reads it. */
const tile = (name: string) =>
  [...main().querySelectorAll('.group-map__tile')]
    .find((item) => item.querySelector('strong')?.textContent === name)
    ?.textContent?.replace(/\s+/g, ' ')
const refresh = (...key: string[]) =>
  act(async () => {
    await querySession.client.refetchQueries({
      predicate: ({ queryKey }) => key.every((part) => queryKey.includes(part)),
      type: 'active',
    })
  })

it('opens a group by its address and says when the tenant does not have it', async () => {
  await open('/resource-groups/outside')
  expect(heading()).toBe('Outside first page')
  expect(sent('GET', '/resource-groups/outside')[0][1]?.headers).toMatchObject({
    Authorization: 'Bearer token',
    'X-Pole-Tenant-ID': 'alpha',
  })
  await route('/resource-groups/missing')
  expect(heading()).toBe('This resource group was not found in alpha')
})

it('pages and searches groups on the server and keeps the rows after a failure', async () => {
  await open('/resource-groups?pageSize=1')
  await click('Next page')
  expect(main().textContent).toContain('Workers')
  expect(main().textContent).not.toContain('Applications')
  refusals['GET /resource-groups'] = [503, { title: 'Inventory is unavailable' }]
  await refresh('inventory')
  expect(main().textContent).toContain('Workers')
  expect(main().textContent).toContain('Inventory is unavailable')
  refusals = {}
  await act(async () => {
    const input = main().querySelector<HTMLInputElement>('[placeholder="Find a group by name"]')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
      input,
      'Outside',
    )
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await submit()
  expect(address()).toBe('/resource-groups?pageSize=1&page=1&search=Outside')
  expect(main().textContent).toContain('Outside first page')
})

it('says in words what each resource is, does and uses', async () => {
  await open('/resource-groups/group')
  expect(tile('checkout')).toContain('Web service')
  expect(tile('checkout')).toContain('Ready')
  expect(tile('checkout')).toContain('Uses orders')
  expect(action('checkoutWeb serviceReady. Uses orders')?.getAttribute('href')).toBe(
    '/web-services/checkout',
  )
  await click('List')
  const row = main().querySelector('tbody tr')!
  expect(row.textContent).toContain('checkout')
  expect(row.textContent).toContain('orders')
  expect(row.textContent).toContain('Open')
})

it('never invents a state', async () => {
  resources = [
    service('checkout'),
    service('hidden', null),
    database('orders', deployment('orders', { status: 'Failed', failureCode: 'QuotaExceeded' })),
  ]
  observations['checkout-deployment'] = {
    observation: { kind: 'Unavailable', reason: 'Timeout' } as unknown as WorkloadObservation,
  }
  connections = [connection({ status: 'Failed', failureCode: 'ApplyFailed' })]
  await open('/resource-groups/group')
  expect(tile('checkout')).toContain('Deployed')
  expect(tile('checkout')).toContain('Uses orders, which it cannot reach')
  expect(tile('hidden')).toContain('State not known')
  expect(tile('orders')).toContain('Failed')
  const attention = main().querySelector('[aria-label="Needs attention"]')!
  expect(attention.textContent).toContain('The last change of orders was not deployed')
  expect(attention.textContent).toContain('Reason: QuotaExceeded')
  expect(attention.textContent).toContain('checkout cannot reach orders')
})

it('shows what it still knows when one of its reads fails', async () => {
  refusals['GET /resource-deployments/observations'] = [503, { title: 'Busy' }]
  refusals['GET /resource-groups/group/connections'] = [503, { title: 'Busy' }]
  await open('/resource-groups/group')
  expect(tile('checkout')).toContain('Deployed')
  expect(main().textContent).toContain('It is not known which resources are ready.')
  expect(main().textContent).toContain('The connections could not be loaded')
  expect(main().textContent).not.toContain('No connections yet')
})

it('does not name the group of a connected resource that the reader cannot see', async () => {
  connections = [
    connection({ destination: connected('ledger', 'pole/postgresql', 'unseen') }),
    connection({
      id: 'known',
      destination: connected('files', 'pole/postgresql', 'second'),
    }),
  ]
  await open('/resource-groups/group')
  expect(tile('ledger')).toContain('In another group')
  expect(tile('files')).toContain('In Workers')
})

it('says when its totals do not cover the whole group', async () => {
  resources = Array.from({ length: 201 }, (_, index) => service(`service-${index}`))
  connections = [connection({ source: connected('service-0', 'pole/web-service') })]
  connectionTotal = 230
  await open('/resource-groups/group')
  expect(main().textContent).toContain('The map and its totals cover 200 of 201 resources.')
  expect(main().textContent).toContain('The counts cover 1 of 230 connections.')
  expect(main().textContent).toContain('50 ready, 151 not checked')
  const [[url]] = observationReads()
  const ids = new URL(String(url)).searchParams.getAll('deploymentId')
  expect(ids).toHaveLength(50)
  // Without a failure the most connected ones are the most useful.
  expect(ids).toContain('service-0-deployment')
})

it('trusts an observation only for the configuration that the resource has', async () => {
  await open('/resource-groups/group')
  expect(tile('checkout')).toContain('Ready')
  // The pods are newer than the resources read before: both are read again.
  observations['checkout-deployment'] = { generation: 2, observation: ready }
  const before = sent('GET', '/resource-groups/group/resources').length
  await refresh('states')
  expect(tile('checkout')).toContain('Updating')
  expect(sent('GET', '/resource-groups/group/resources').length).toBe(before + 1)
  resources = [
    service('checkout', deployment('checkout', { desiredGeneration: 2, observedGeneration: 2 })),
    database('orders'),
  ]
  await refresh('contents')
  expect(tile('checkout')).toContain('Ready')
  // The resources are newer than the pods.
  resources = [
    service('checkout', deployment('checkout', { desiredGeneration: 3, observedGeneration: 3 })),
    database('orders'),
  ]
  await refresh('contents')
  expect(tile('checkout')).toContain('Deployed')
})

it('observes a changing group at most every ten seconds', async () => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] })
  await open('/resource-groups/group')
  expect(observationReads()).toHaveLength(1)
  for (let generation = 2; generation < 52; generation++) {
    resources = [
      service(
        'checkout',
        deployment('checkout', { desiredGeneration: generation, observedGeneration: generation }),
      ),
      database('orders'),
    ]
    await refresh('contents')
    await act(async () => vi.advanceTimersByTime(150))
  }
  expect(observationReads()).toHaveLength(1)
  await act(async () => vi.advanceTimersByTime(3000))
  expect(observationReads()).toHaveLength(2)
  await act(async () => vi.advanceTimersByTime(20000))
  expect(observationReads()).toHaveLength(2)
})

it.each([
  ['pole/postgresql', 'The container stops soon after each start. Its logs may say why.'],
  // No page of SeaweedFS shows its logs.
  ['pole/seaweedfs', 'The container stops soon after each start.'],
])('explains an instance of %s that keeps stopping', async (type, text) => {
  resources = [registration('orders', type)]
  connections = []
  observations['orders-deployment'] = {
    observation: {
      ...ready,
      ready: false,
      readyReplicas: 0,
      pods: [{ name: 'pod', ready: false, restartCount: 3, reasons: ['CrashLoopBackOff'] }],
    } as unknown as WorkloadObservation,
  }
  await open('/resource-groups/group')
  const problem = main().querySelector('[aria-label="Needs attention"]')!.textContent
  expect(problem).toContain(`orders is not ready${text}`)
  expect(problem!.includes('logs')).toBe(text.includes('logs'))
})

it('keeps the states it knows when a resource is added, and does not read again at once', async () => {
  observations['orders-deployment'] = {
    observation: {
      ...ready,
      ready: false,
      readyReplicas: 0,
      pods: [
        {
          name: 'pod',
          phase: 'Pending',
          ready: false,
          restartCount: 0,
          reasons: ['ImagePullBackOff'],
        },
      ],
    } as unknown as WorkloadObservation,
  }
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] })
  await open('/resource-groups/group')
  const attention = () => main().querySelector('[aria-label="Needs attention"]')?.textContent
  expect(attention()).toContain('orders is not ready')
  resources = [...resources, service('added')]
  await refresh('contents')
  expect(tile('checkout')).toContain('Ready')
  expect(tile('orders')).toContain('Not ready')
  expect(attention()).toContain('orders is not ready')
  expect(tile('added')).toContain('Deployed')
  expect(observationReads()).toHaveLength(1)
  await act(async () => vi.advanceTimersByTime(10000))
  expect(observationReads()).toHaveLength(2)
  expect(tile('added')).toContain('Ready')
  resources = resources.filter((item) => item.resourceId !== 'added')
  await refresh('contents')
  expect(tile('orders')).toContain('Not ready')
  expect(observationReads()).toHaveLength(2)
})

it('observes another page of the resources at once', async () => {
  resources = Array.from({ length: 21 }, (_, index) => service(`service-${index}`))
  await open('/resource-groups/group/resources')
  expect(observationReads()).toHaveLength(1)
  await click('Next page')
  expect(observationReads()).toHaveLength(2)
  expect(main().querySelector('tbody')!.textContent).toContain('service-20Web serviceReady')
})

it('tells a connection that is still being opened from one that does not work', async () => {
  connections = [connection({ status: 'Pending' })]
  await open('/resource-groups/group')
  expect(tile('checkout')).toContain('Uses orders, a connection that is still being opened')
  expect(main().textContent).toContain('A dotted line is still being opened.')
  expect(main().querySelector('[aria-label="Needs attention"]')).toBeNull()
})

it('gives the reason of a failed connection and opens the resource that uses it', async () => {
  connections = [connection({ status: 'Failed', failureCode: 'OwnershipConflict' })]
  await open('/resource-groups/group')
  const attention = main().querySelector('[aria-label="Needs attention"]')!
  expect(attention.textContent).toContain('Reason: OwnershipConflict.')
  expect(action('Open checkout', attention)?.getAttribute('href')).toBe('/web-services/checkout')
  expect(main().textContent).not.toContain('A dotted line')
})

it.each(['Deleting', 'Suspended'] as const)(
  'leaves out a closed connection (%s)',
  async (status) => {
    connections = [
      connection({
        status,
        destination: connected('ledger', 'pole/postgresql', 'second'),
      }),
    ]
    await open('/resource-groups/group')
    expect(tile('checkout')).not.toContain('Uses')
    expect(tile('ledger')).toBeUndefined()
  },
)

describe('a deleted resource whose data is kept', () => {
  const later = '2099-01-06T10:00:00Z'
  const over = '2026-01-01T00:00:00Z'
  const deletedCache = (keptUntilUtc: string, state: Partial<ResourceDeploymentState> = {}) => ({
    ...database('orders', deployment('orders', state)),
    keptUntilUtc,
  })
  const retried: Partial<ResourceDeploymentState> = {
    status: 'Failed',
    failureCode: 'TargetUnavailable',
    failedAttempts: 1,
    retryable: true,
  }

  it.each<[string, string, Partial<ResourceDeploymentState>]>([
    ['Deleted', later, {}],
    ['Deleted', later, retried],
    ['Deleted, its data is being erased', over, {}],
    ['Deleted, its data is being erased', over, { desiredOperation: 'Delete' }],
  ])('says "%s" when it is kept until %s and its deployment is %j', async (label, until, state) => {
    resources = [service('checkout'), deletedCache(until, state)]
    connections = [connection({ status: 'Suspended' })]
    await open('/resource-groups/group')
    expect(tile('orders')).toContain(label)
    expect(main().querySelector('[aria-label="Needs attention"]')).toBeNull()
    expect(main().textContent).toContain('All connections are suspended')
    expect(main().textContent).not.toContain('No connections yet')
    for (const [url] of observationReads()) expect(String(url)).not.toContain('orders-deployment')
  })

  it('says it in the list of all resources too', async () => {
    resources = [deletedCache(later, retried), { ...deletedCache(over), resourceId: 'old' }]
    await open('/resource-groups/group/resources')
    const row = (id: string) =>
      main().querySelector(`[data-testid="resource-row-${id}"] .status`)?.textContent
    expect([row('orders'), row('old')]).toEqual(['Deleted', 'Being erased'])
  })

  it.each<[string, string, Partial<ResourceDeploymentState>]>([
    ['is deleted, but it could not be stopped', later, { status: 'Failed', retryable: false }],
    ['is deleted, but it could not be stopped', later, { ...retried, failedAttempts: 5 }],
    ['could not be deleted', over, { ...retried, desiredOperation: 'Delete', failedAttempts: 5 }],
  ])('needs attention and "%s" when it is kept until %s with %j', async (title, until, state) => {
    resources = [deletedCache(until, { failureCode: 'OwnershipConflict', ...state })]
    await open('/resource-groups/group')
    const attention = main().querySelector('[aria-label="Needs attention"]')!
    expect(attention.textContent).toContain(`orders ${title}`)
    expect(attention.textContent).toContain(`Reason: ${state.failureCode ?? 'OwnershipConflict'}.`)
    expect(tile('orders')).toContain(
      state.desiredOperation === 'Delete' ? 'Deleted, not erased' : 'Deleted, not stopped',
    )
  })

  it('counts one that could not be stopped with those that need attention', async () => {
    connections = []
    resources = [
      deletedCache(later, { status: 'Failed', failureCode: 'OwnershipConflict', retryable: false }),
      { ...deletedCache(later), resourceId: 'old', displayName: 'old' },
      ...Array.from({ length: 40 }, (_, index) => service(`service-${index}`)),
    ]
    await open('/resource-groups/group')
    expect(main().textContent).toContain('42 resources: 1 need attention')
    expect(main().textContent).toContain(', 1 deleted.')
  })

  it.each<[string | null, string, Partial<ResourceDeploymentState>]>([
    [null, later, { failureCode: 'SeaweedFSAccessClosing', failedAttempts: 4 }],
    [
      'its S3 address is still open',
      later,
      { failureCode: 'SeaweedFSAccessClosing', failedAttempts: 5 },
    ],
    // An attempt that runs has no code.
    [
      'its S3 address is still open',
      later,
      { status: 'Reconciling', failureCode: null, failedAttempts: 5 },
    ],
    // A normal erasure takes that many steps.
    [
      null,
      over,
      { failureCode: 'SeaweedFSStorageCleanup', desiredOperation: 'Delete', failedAttempts: 5 },
    ],
    ['could not be deleted', over, { desiredOperation: 'Delete', retryable: false }],
  ])(
    'names the problem %j of a SeaweedFS that is kept until %s with %j',
    async (title, until, state) => {
      connections = []
      resources = [
        { ...deletedCache(until, { ...retried, ...state }), resourceTypeId: 'pole/seaweedfs' },
      ]
      await open('/resource-groups/group')
      const attention = main().querySelector('[aria-label="Needs attention"]')
      if (title) expect(attention?.textContent).toContain(title)
      else {
        expect(attention).toBeNull()
        expect(tile('orders')).toContain('Deleted')
      }
    },
  )
})

it('shows every problem in its place', async () => {
  resources = [
    ...[0, 1, 2, 3].map((index) =>
      service(
        `failed-${index}`,
        deployment(`failed-${index}`, { status: 'Failed', failureCode: 'QuotaExceeded' }),
      ),
    ),
    service('checkout'),
    database('orders'),
  ]
  connections = [connection({ status: 'Failed', failureCode: 'OwnershipConflict' })]
  await open('/resource-groups/group')
  const attention = main().querySelector('[aria-label="Needs attention"]')!
  expect(attention.querySelectorAll('li')).toHaveLength(4)
  await click('Show all 5 problems')
  expect(attention.querySelectorAll('li')).toHaveLength(5)
  expect(attention.textContent).toContain('checkout cannot reach orders')
})

it('opens the creation page of a type with this group', async () => {
  await open('/resource-groups/group')
  await click('New resource')
  await act(async () => container.querySelector<HTMLElement>('[role="menuitem"]')!.click())
  expect(address()).toBe('/web-services/new?group=group')
})

it('shows the activity of the group with its isolation scopes', async () => {
  const ofGroup = { resourceGroupId: 'group' }
  history = [
    {
      id: 'record',
      actionId: 'pole/resource-group.isolation-scope-created',
      occurredAtUtc: '2026-01-01T00:00:00Z',
      actor: { kind: 'User', userId: 'ada', email: 'ada@example.com' },
      subjects: [
        { ...ofGroup, type: 'pole/resource-group', id: 'group', name: 'Applications' },
        { ...ofGroup, type: 'pole/isolation-scope', id: 'staging', name: 'staging' },
      ],
      changes: [],
    },
  ]
  await open('/resource-groups/group/activity')
  const [[url]] = sent('GET', '/audit-records/resource')
  const query = new URL(String(url)).searchParams
  expect(query.get('resourceType')).toBe('pole/resource-group')
  expect(query.get('resourceId')).toBe('group')
  expect(main().textContent).toContain('ada created the isolation scope staging')
})

it('offers the first resource of an empty group once', async () => {
  resources = []
  connections = []
  await open('/resource-groups/group')
  expect(main().textContent).toContain('No resources yet')
  expect(
    [...main().querySelectorAll('button')].filter((item) =>
      item.textContent?.startsWith('New resource'),
    ),
  ).toHaveLength(1)
  expect(observationReads()).toHaveLength(0)
})

it('keeps the page of the resources in the address', async () => {
  resources = [service('checkout'), registration('removed', 'removed/provider', null)]
  await open('/resource-groups/group/resources?pageSize=1')
  const first = address()
  expect(main().querySelector('tbody')!.textContent).toContain('checkout')
  expect(main().querySelector('tbody')!.textContent).toContain('Uses 1')
  await click('Next page')
  const second = address()
  // A provider that this console does not know has a name here, but no page.
  expect(main().querySelector('tbody')!.textContent).toContain('removed/provider')
  expect(main().querySelector('tbody a')).toBeNull()
  await route(first)
  expect(main().querySelector('tbody')!.textContent).toContain('checkout')
  await route(second)
  expect(main().querySelector('tbody')!.textContent).toContain('removed/provider')
  await route(first)
  await click('checkout', main().querySelector('tbody')!)
  expect(window.location.pathname).toBe('/web-services/checkout')
})

it('keeps a draft across sections and token renewal, guards leaving and shows field errors', async () => {
  await open('/resource-groups/group/configuration')
  await fill('Description', 'Private draft')
  await click('Overview')
  await click('Configuration, unsaved changes'.replace(',', ' ●,'))
  expect(field('Description').value).toBe('Private draft')
  await act(async () => render('alpha', 'Owner', 'renewed-token'))
  await refresh('detail')
  expect(sent('GET', '/resource-groups/group').at(-1)![1]?.headers).toMatchObject({
    Authorization: 'Bearer renewed-token',
  })
  expect(field('Description').value).toBe('Private draft')
  await click('Web service list', container)
  expect(dialog().textContent).toContain('Discard unsaved changes')
  await click('Cancel', dialog())
  refusals['PUT /resource-groups/group'] = [
    400,
    { title: 'Validation failed', errors: { 'Body.Description': ['Description is rejected.'] } },
  ]
  await submit()
  expect(field('Description').value).toBe('Private draft')
  expect(field('Description').getAttribute('aria-invalid')).toBe('true')
  expect(main().textContent).toContain('Description is rejected.')
  refusals = {}
  await submit()
  expect(groups[0].description).toBe('Private draft')
  expect(container.textContent).toContain('Changes saved for Applications.')
  expect(action('Discard changes', main())).toBeUndefined()
})

it('discards a draft only after a question', async () => {
  await open('/resource-groups/group/configuration')
  await fill('Description', 'Private draft')
  await click('Discard changes')
  await click('Cancel', dialog())
  expect(field('Description').value).toBe('Private draft')
  await click('Discard changes')
  await click('Discard changes', dialog())
  expect(field('Description').value).toBe('Production workloads')
})

it('creates a group on its own page and opens it', async () => {
  await open('/resource-groups')
  await click('New group')
  expect(window.location.pathname).toBe('/resource-groups/new')
  expect(requiredLabels(container)).toEqual(['Name'])
  await fill('Name', 'New environment')
  await click('Web service list', container)
  expect(dialog()).toBeTruthy()
  await click('Cancel', dialog())
  refusals['POST /resource-groups'] = [
    400,
    { title: 'Validation failed', errors: { 'Body.Name': ['Choose a unique name.'] } },
  ]
  await submit()
  expect(field('Name').value).toBe('New environment')
  expect(main().textContent).toContain('Choose a unique name.')
  refusals = {}
  await submit()
  expect(heading()).toBe('New environment')
  expect(window.location.pathname).toBe('/resource-groups/created')
})

it('deletes an empty group and keeps the reason of a refusal', async () => {
  await open('/resource-groups/second')
  await click('More actions')
  await click('Delete group', container)
  expect(dialog().textContent).toContain('Roles in this group end.')
  refusals['DELETE /resource-groups/second'] = [409, { title: 'A deployment is still running.' }]
  await click('Delete group', dialog())
  expect(dialog().textContent).toContain('A deployment is still running.')
  refusals = {}
  await click('Delete group', dialog())
  expect(window.location.pathname).toBe('/resource-groups')
  expect(container.textContent).toContain('Workers is being deleted.')
  expect(main().querySelector('table')!.textContent).not.toContain('Workers')
})

it('does not delete a group that still has resources', async () => {
  await open('/resource-groups/group/activity')
  await click('More actions')
  await click('Delete group', container)
  expect(dialog().textContent).toContain('The group still has 2 resources. Delete them first.')
  expect((action('Delete group', dialog()) as HTMLButtonElement).disabled).toBe(true)
})

it('keeps the typed name of a new isolation scope over a look at another section', async () => {
  await open('/resource-groups/group/isolation')
  await click('New isolation scope')
  await fill('Name', 'staging')
  await click('Overview')
  await click('Isolation ●, unsaved changes')
  expect(field('Name').value).toBe('staging')
  await click('Cancel')
  await click('Overview')
  await click('Isolation')
  expect(action('New isolation scope')).toBeDefined()
})

it('creates and deletes an isolation scope', async () => {
  await open('/resource-groups/group/isolation')
  expect(main().querySelector('tbody')!.textContent).toContain('pole-default')
  expect(action('Delete default')).toBeUndefined()
  await click('New isolation scope')
  refusals['POST /resource-groups/group/isolation-scopes'] = [
    400,
    { title: 'Validation failed', errors: { 'Body.Name': ['The name is reserved.'] } },
  ]
  await fill('Name', 'default')
  await submit()
  expect(field('Name').getAttribute('aria-invalid')).toBe('true')
  expect(main().textContent).toContain('The name is reserved.')
  refusals = {}
  await fill('Name', 'staging')
  await submit()
  expect(container.textContent).toContain('Isolation scope staging was created.')
  expect(main().querySelector('tbody')!.textContent).toContain('stagingNot used yet')
  await click('Delete staging')
  refusals['DELETE /resource-groups/group/isolation-scopes/new'] = [
    409,
    { title: 'A resource uses this scope.' },
  ]
  await click('Delete isolation scope', dialog())
  expect(dialog().textContent).toContain('A resource uses this scope.')
  refusals = {}
  await click('Delete isolation scope', dialog())
  expect(container.querySelector('dialog')).toBeNull()
  expect(main().querySelector('tbody')!.textContent).not.toContain('staging')
})

it('explains a namespace that is not ready and tries again', async () => {
  cells = [cell('default', { state: 'failed', failureCode: 'NamespaceOwnershipConflict' })]
  await open('/resource-groups/group/isolation')
  expect(main().textContent).toContain('A namespace with this name belongs to somebody else.')
  await click('Try again now')
  expect(sent('POST', '/runtime-cells/default-cell/retry')).toHaveLength(1)
  expect(main().textContent).toContain('Being prepared')
  expect(action('Try again now')).toBeUndefined()
})

it('does not hide a namespace that is not ready behind a ready one of the same scope', async () => {
  cells = [
    cell('default', { id: 'one', kubernetesNamespace: 'pole-one' }),
    cell('default', {
      id: 'two',
      kubernetesNamespace: 'pole-two',
      state: 'failed',
      failureCode: 'NamespaceOperationFailed',
    }),
  ]
  await open('/resource-groups/group/isolation')
  const row = main().querySelector('tbody')!.textContent
  expect(row).toContain('Not ready')
  expect(row).toContain('pole-one')
  expect(row).toContain('pole-two')
  expect(main().textContent).toContain('The namespace pole-two of “default” is not ready')
  await click('Try again now')
  expect(sent('POST', '/runtime-cells/two/retry')).toHaveLength(1)
})

it('does not say that a namespace is unused when its state could not be read', async () => {
  refusals['GET /resource-groups/group/runtime-cells'] = [503, { title: 'Busy' }]
  await open('/resource-groups/group/isolation')
  expect(main().querySelector('tbody')!.textContent).toContain('Not known')
  expect(main().textContent).toContain('The state of the namespaces could not be loaded.')
})

it('offers no action to a reader', async () => {
  scopes = [scope(), scope({ id: 'staging', name: 'staging', isDefault: false })]
  cells = [cell('default', { state: 'failed', failureCode: 'NamespaceOperationFailed' })]
  await open('/resource-groups', 'Viewer')
  expect(action('New group', main())).toBeUndefined()
  for (const section of ['', '/resources', '/isolation', '/configuration', '/activity']) {
    await route(`/resource-groups/group${section}`)
    const offered = [...main().querySelectorAll('button')].map((item) => item.textContent)
    for (const label of [
      'New resource',
      'More actions',
      'New isolation scope',
      'Delete',
      'Try again now',
      'Save changes',
    ])
      expect(offered.join(), `${section}: ${label}`).not.toContain(label)
  }
  await route('/resource-groups/new')
  expect(main().textContent).toContain('Your tenant access cannot create resource groups.')
})

it('leaves a group that Git manages to Git', async () => {
  groups[0] = {
    ...group,
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://github.com/example/repo',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    } as unknown as ResourceGroup['gitOps'],
  }
  await open('/resource-groups/group/configuration')
  expect(main().textContent).toContain('Edit this configuration in Git.')
  expect(action('More actions', main())).toBeUndefined()
})

it('aborts the reads of the tenant before and asks nothing for a lost one', async () => {
  const pending = deferred<Response>()
  const answer = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((url, init) =>
    String(url).endsWith('/resource-groups/group') &&
    new Headers(init?.headers).get('X-Pole-Tenant-ID') === 'alpha'
      ? pending.promise
      : answer(url, init),
  )
  await open('/resource-groups/group')
  const [old] = sent('GET', '/resource-groups/group')
  await act(async () => render('beta'))
  expect(old[1]?.signal?.aborted).toBe(true)
  await act(async () =>
    pending.resolve(await jsonResponse({ ...group, name: 'Stale private group' })),
  )
  expect(container.textContent).not.toContain('Stale private group')
  fetchMock.mockClear()
  await act(async () => render(null))
  expect(fetchMock).not.toHaveBeenCalled()
  expect(main().textContent).toContain('This tenant is unavailable')
})
