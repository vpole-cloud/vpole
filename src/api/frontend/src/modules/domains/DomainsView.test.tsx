// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster, pausedCluster } from '../../test/cluster'
import { inMenu } from '../../test/inMenu'
import { requiredLabels } from '../../test/requiredLabels'
import { act } from 'react'
import { deferred, strictFetch } from '../../test/http'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import type { HostnameBinding, TenantDomainZone, WebService } from '../../types'
import { DomainsView } from './DomainsView'
import { SessionQueries } from '../../data/SessionQueries'
import { RealtimeProvider } from '../../realtime/RealtimeProvider'
import { createRealtimeConnection } from '../../realtime/connection'
import { createRealtimeSession } from '../../realtime/sessionApi'
import { FakeConnection } from '../../test/fakeRealtimeConnection'

vi.mock('../../realtime/connection', () => ({ createRealtimeConnection: vi.fn() }))
vi.mock('../../realtime/sessionApi', () => ({
  createRealtimeSession: vi.fn(),
  revokeRealtimeSession: vi.fn(async () => {}),
}))

const zone: TenantDomainZone = {
  id: 'zone',
  tenantId: 'alpha',
  label: 'company',
  domain: 'company.apps.test',
  kind: 'managed-reservation',
  technicalName: 'company-zone',
  revision: 1,
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-02T00:00:00Z',
}
const custom: HostnameBinding = {
  id: 'old',
  tenantId: 'alpha',
  tenantDomainZoneId: zone.id,
  resourceType: 'pole/web-service',
  resourceId: 'app',
  resourceDeploymentId: 'dep',
  relativeName: 'api',
  hostname: 'api.company.apps.test',
  kind: 'custom',
  technicalName: 'api-alias',
  createdAtUtc: zone.createdAtUtc,
}
let service: WebService
let targetAvailable: boolean
let paused: boolean
let createFails: boolean
let root: Root
let container: HTMLDivElement
let liveConnection: FakeConnection
let heldZones: Promise<Response> | undefined
let zoneRows: TenantDomainZone[]
let zonesFail: boolean
let currentZone: TenantDomainZone
let ownerCount: number
let bindingOwnership: TenantDomainZone['gitOps']
let ownersFail: boolean
let zoneFail: boolean
let heldZone: Promise<Response> | undefined
let heldOwners: Promise<Response> | undefined
const requests = strictFetch()
const fetchMock = requests.fetch
const json = (value: unknown) => Promise.resolve(new Response(JSON.stringify(value)))
const registry = createAppRegistry([
  {
    id: 'domains',
    views: [
      {
        id: 'domains',
        label: 'Domains',
        path: '/domains',
        navigation: inMenu,
        component: DomainsView,
        access: 'tenant',
      },
    ],
  },
  {
    id: 'web',
    views: [
      {
        id: 'web-services',
        label: 'Web services',
        path: '/web-services',
        navigation: inMenu,
        workspace: { defaultSection: 'overview' },
        component: () => null,
        access: 'tenant',
      },
    ],
    resourceTypes: [{ id: 'pole/web-service', label: 'Web service', viewId: 'web-services' }],
  },
  {
    id: 'groups',
    views: [
      {
        id: 'resource-groups',
        label: 'Groups',
        path: '/resource-groups',
        navigation: inMenu,
        component: () => null,
        access: 'tenant',
      },
    ],
    resourceTypes: [{ id: 'pole/resource-group', label: 'Group', viewId: 'resource-groups' }],
  },
])
beforeEach(() => {
  requests.reset()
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
  window.history.replaceState({}, '', '/domains')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  service = {
    id: 'app',
    name: 'Application',
    isolationScopeId: 'scope',
    exposure: { mode: 'Public' },
    placement: {
      deploymentId: 'dep',
      status: 'Applied',
      desiredOperation: 'Apply',
      desiredGeneration: 2,
      observedGeneration: 2,
      deploymentRevision: 2,
    },
  } as WebService
  targetAvailable = true
  paused = false
  createFails = false
  heldZones = undefined
  zoneRows = [zone]
  zonesFail = false
  currentZone = { ...zone }
  ownerCount = 26
  bindingOwnership = null
  ownersFail = false
  zoneFail = false
  heldZone = undefined
  heldOwners = undefined
  vi.mocked(createRealtimeConnection).mockImplementation(() => {
    liveConnection = new FakeConnection()
    return liveConnection
  })
  vi.mocked(createRealtimeSession).mockImplementation(async () => ({
    expiresAtUtc: new Date(Date.now() + 300000).toISOString(),
  }))
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    const tenantId = new Headers(init?.headers).get('X-Pole-Tenant-ID')
    if (
      tenantId === 'beta' &&
      (url.pathname.endsWith('/domain-zones') || url.pathname.endsWith('/hostnames'))
    )
      return json([])
    if (url.pathname.endsWith('/cluster'))
      return json(paused ? pausedCluster : { ...openCluster, publicAccess: targetAvailable })
    if (url.pathname.endsWith('/domain-zones')) {
      if (init?.method === 'POST')
        return createFails
          ? Promise.resolve(
              new Response(
                JSON.stringify({
                  code: 'domains.zone.already-reserved',
                  detail: 'foreign-private-canary',
                }),
                { status: 409 },
              ),
            )
          : json(zone)
      return (
        heldZones ??
        (zonesFail ? Promise.resolve(new Response('{}', { status: 503 })) : json(zoneRows))
      )
    }
    if (url.pathname.endsWith('/domain-zones/zone')) {
      if (init?.method === 'DELETE') return Promise.resolve(new Response(null, { status: 204 }))
      return (
        heldZone?.then((response) => response.clone()) ??
        (zoneFail ? Promise.resolve(new Response('{}', { status: 503 })) : json(currentZone))
      )
    }
    if (url.pathname.endsWith('/domain-zones/zone/bindings'))
      return (
        heldOwners?.then((response) => response.clone()) ??
        (ownersFail
          ? Promise.resolve(new Response('{}', { status: 503 }))
          : json(ownerSnapshot(Number(url.searchParams.get('pageNumber')))))
      )
    if (url.pathname.endsWith('/resource-groups/group'))
      return json({ id: 'group', name: 'Production' })
    // Whoever acted in the activity is named after the members of the tenant.
    if (url.pathname.endsWith('/members')) return json([])
    if (url.pathname.endsWith('/audit-records/resource'))
      return json({
        items: [
          {
            id: 'audit-zone',
            actionId: 'pole/domain-zone.created',
            occurredAtUtc: '2026-01-01T00:00:00Z',
            actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
            subjects: [
              {
                type: 'pole/domain-zone',
                id: url.searchParams.get('resourceId'),
                name: 'company',
                resourceGroupId: null,
              },
            ],
            changes: [{ field: 'label', values: { before: null, after: 'company' } }],
            visibility: 'ResourceReaders',
          },
        ],
        nextCursor: null,
        retentionDays: 365,
      })
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(fetchMock))
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
  vi.useRealTimers()
})
async function render(
  role: 'Owner' | 'Viewer' = 'Owner',
  tenantId = 'alpha',
  path = '/domains',
  token = 'token',
  live = false,
) {
  window.history.replaceState(null, '', path)
  const tenant = { id: tenantId, name: tenantId, role, isDefault: true }
  const content = (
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
    />
  )
  await act(async () =>
    root.render(
      live ? (
        <SessionQueries identity="http://localhost:true:user">
          <RealtimeProvider baseUrl="http://localhost" token={token} enabled userId="user">
            {content}
          </RealtimeProvider>
        </SessionQueries>
      ) : (
        content
      ),
    ),
  )
}
const visible = (element: Element) => !element.closest('[hidden]')
const text = () =>
  [...container.querySelectorAll('#app-content *')]
    .filter(visible)
    .map((item) => item.textContent)
    .join(' ')
async function click(name: string) {
  await act(async () => {
    const scope = container.querySelector('dialog[open]') ?? container
    const element = [...scope.querySelectorAll<HTMLElement>('button,a')].find(
      (item) =>
        visible(item) && (item.textContent === name || item.getAttribute('aria-label') === name),
    )
    if (!element) throw new Error(`Missing action ${name}`)
    element.click()
  })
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

it('separates create and ownership, links resource/group and shows target failure with bounded pages', async () => {
  await render()
  expect(container.querySelector('form')).toBeNull()
  await click(zone.domain)
  expect(text()).toContain('Production')
  expect(text()).toContain('IngressApplyFailed')
  expect(text()).toContain('Generation 1/2')
  const owner = [...container.querySelectorAll<HTMLAnchorElement>('a')].find(
    (item) => item.textContent === 'Application',
  )!
  expect(owner.pathname).toMatch(/^\/web-services\/[^/]+\/configuration$/)
  expect(
    [...container.querySelectorAll<HTMLButtonElement>('button')].find(
      (item) => item.textContent === 'Remove reservation',
    )!.disabled,
  ).toBe(true)
  await click('Next owners')
  expect(
    fetchMock.mock.calls.some(([url]) => String(url).includes('pageNumber=2&pageSize=25')),
  ).toBe(true)
})

it('shows zone activity from the zone timeline', async () => {
  await render()
  await click(zone.domain)
  await click('Activity')
  const request = fetchMock.mock.calls
    .map(([url]) => new URL(String(url), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/audit-records/resource'))
    .at(-1)
  expect(request?.searchParams.get('resourceType')).toBe('pole/domain-zone')
  expect(request?.searchParams.get('resourceId')).toBe(zone.id)
  expect(text()).toContain('ada created the domain zone')
  const owners = [...container.querySelectorAll('h2')].find(
    (item) => item.textContent === 'Hostname owners',
  )!
  expect(visible(owners)).toBe(false)
})

it('retains a dirty reservation across workspace tabs and exposes safe conflict guidance', async () => {
  await render()
  await click('Reserve zone')
  await fill('Zone label', 'company')
  await fill('Technical name', 'company-zone')
  await click('All zones')
  await click('Reserve zone')
  expect(field('Zone label').value).toBe('company')
  createFails = true
  await act(async () =>
    container
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(text()).toContain('already reserved')
  expect(text()).not.toContain('foreign-private-canary')
  expect(JSON.stringify(localStorage)).not.toContain('company')
})

it('reserves no zone while new applications are paused', async () => {
  paused = true
  await render()
  await click('Reserve zone')
  expect(text()).toContain('New applications are paused')
  expect(text()).not.toContain('The cluster has no public access')
  expect(container.querySelector('fieldset')!.disabled).toBe(true)
})

it('reserves no zone without public access, and says who can configure it', async () => {
  targetAvailable = false
  await render()
  await click('Reserve zone')
  await fill('Zone label', 'company')
  await fill('Technical name', 'company-zone')
  expect(text()).toContain('The cluster has no public access. Ask a platform administrator')
  await act(async () =>
    container
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
})

it('preserves a reservation draft when credentials refresh and sends the new credential', async () => {
  await render()
  await click('Reserve zone')
  expect(requiredLabels(container)).toEqual(['Technical name', 'Zone label'])
  await fill('Zone label', 'draft')
  await fill('Technical name', 'draft-zone')
  expect(text()).toContain('draft.apps.test')
  await render('Owner', 'alpha', '/domains', 'fresh')
  expect(field('Zone label').value).toBe('draft')
  await act(async () =>
    container
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const post = fetchMock.mock.calls.find(
    ([url, init]) => String(url).endsWith('/domain-zones') && init?.method === 'POST',
  )!
  expect(new Headers(post[1]?.headers).get('Authorization')).toBe('Bearer fresh')
  expect(JSON.parse(String(post[1]!.body))).toEqual({ label: 'draft', technicalName: 'draft-zone' })
})

async function domainHint() {
  await act(async () =>
    liveConnection.changed({
      version: 1,
      topic: 'domains',
      tenantId: 'alpha',
      resourceId: 'other-binding',
    }),
  )
  await act(async () => vi.advanceTimersByTimeAsync(250))
}

const reservationDeletes = () =>
  fetchMock.mock.calls.filter(
    ([url, init]) => String(url).endsWith('/domain-zones/zone') && init?.method === 'DELETE',
  )
const reservationButton = () =>
  [...container.querySelectorAll<HTMLButtonElement>('button')].find(
    (item) => visible(item) && item.textContent === 'Remove reservation',
  )!
const reservationConfirm = () =>
  [...container.querySelectorAll<HTMLButtonElement>('dialog[open] button')].find(
    (item) => item.textContent === 'Remove reservation',
  )!
function ownerSnapshot(pageNumber = 1) {
  return {
    items: ownerCount
      ? [
          {
            binding: custom,
            gitOps: bindingOwnership,
            resourceDisplayName: 'Application',
            resourceGroupId: 'group',
            placement: {
              ...service.placement,
              status: 'Failed',
              observedGeneration: 1,
              failureCode: 'IngressApplyFailed',
            },
          },
        ]
      : [],
    totalCount: ownerCount,
    pageNumber,
    pageSize: 25,
  }
}
async function removableReservation() {
  vi.useFakeTimers()
  ownerCount = 0
  await render('Owner', 'alpha', '/domains', 'token', true)
  await click(zone.domain)
  await act(async () => vi.advanceTimersByTimeAsync(500))
}

it.each(['zone', 'owners', 'both'] as const)(
  'removes the exact loaded reservation during held %s push reads without treating fetch activity as missing ownership evidence',
  async (heldRead) => {
    await removableReservation()
    const zoneRead = deferred<Response>()
    const ownerRead = deferred<Response>()
    if (heldRead !== 'owners') heldZone = zoneRead.promise
    if (heldRead !== 'zone') heldOwners = ownerRead.promise
    await domainHint()
    expect.soft(reservationButton().disabled).toBe(false)
    await click('Remove reservation')
    expect(container.querySelector('dialog[open]')).not.toBeNull()
    await click('Remove reservation')
    expect(reservationDeletes()).toHaveLength(1)
    const [url, command] = reservationDeletes()[0]
    expect(String(url)).toBe('http://localhost/api/v1/domain-zones/zone')
    expect(new Headers(command?.headers).get('X-Pole-Tenant-ID')).toBe('alpha')
    expect(new Headers(command?.headers).get('Authorization')).toBe('Bearer token')
    expect(command?.body).toBeUndefined()
    heldZone = undefined
    heldOwners = undefined
    await act(async () => {
      zoneRead.resolve(new Response(JSON.stringify(currentZone)))
      ownerRead.resolve(new Response(JSON.stringify(ownerSnapshot())))
    })
  },
)

it.each(['zone', 'owners'] as const)(
  'blocks an open reservation removal after a %s read failure and throughout its held retry',
  async (failedRead) => {
    await removableReservation()
    await click('Remove reservation')
    zoneFail = failedRead === 'zone'
    ownersFail = failedRead === 'owners'
    await domainHint()
    expect.soft(reservationConfirm().disabled).toBe(true)
    await click('Remove reservation')
    expect(reservationDeletes()).toHaveLength(0)
    zoneFail = false
    ownersFail = false
    const read = deferred<Response>()
    if (failedRead === 'zone') heldZone = read.promise
    else heldOwners = read.promise
    await domainHint()
    expect(reservationConfirm().disabled).toBe(true)
    await click('Remove reservation')
    expect(reservationDeletes()).toHaveLength(0)
    heldZone = undefined
    heldOwners = undefined
    await act(async () =>
      read.resolve(
        new Response(JSON.stringify(failedRead === 'zone' ? currentZone : ownerSnapshot())),
      ),
    )
    expect(reservationConfirm().disabled).toBe(false)
  },
)

it.each(['owners', 'revision', 'kind'] as const)(
  'does not retarget an open reservation removal when current %s metadata changes',
  async (changedField) => {
    await removableReservation()
    await click('Remove reservation')
    if (changedField === 'owners') ownerCount = 1
    if (changedField === 'revision') currentZone = { ...currentZone, revision: 2 }
    if (changedField === 'kind') currentZone = { ...currentZone, kind: 'generated' }
    await domainHint()
    expect.soft(reservationConfirm().disabled).toBe(true)
    await click('Remove reservation')
    expect(reservationDeletes()).toHaveLength(0)
  },
)

it('requires initial owner evidence and current tenant management rights for reservation removal', async () => {
  ownerCount = 0
  const read = deferred<Response>()
  heldOwners = read.promise
  await render()
  await click(zone.domain)
  expect(reservationButton().disabled).toBe(true)
  heldOwners = undefined
  await act(async () => read.resolve(new Response(JSON.stringify(ownerSnapshot()))))
  await click('Remove reservation')
  await render('Viewer')
  expect(reservationConfirm()?.disabled ?? true).toBe(true)
  expect(reservationDeletes()).toHaveLength(0)
  await render('Owner', 'beta')
  expect(container.querySelector('dialog[open]')).toBeNull()
  expect(reservationDeletes()).toHaveLength(0)
})

it('shows GitOps ownership and prevents manual removal of a managed reservation', async () => {
  currentZone = {
    ...zone,
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://github.com/pole/declarations',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  }
  ownerCount = 0
  await render()
  await click(zone.domain)
  expect(text()).toContain('Managed by GitOps')
  const remove = [...container.querySelectorAll<HTMLButtonElement>('button')].find(
    (item) => item.textContent === 'Remove reservation',
  )!
  expect(remove.disabled).toBe(true)
})

it('shows independent GitOps ownership on a hostname usage', async () => {
  bindingOwnership = {
    sourceId: 'hostname-source',
    sourceUrl: 'https://github.com/pole/domains',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  await render()
  await click(zone.domain)
  expect(text()).toContain('Managed by GitOps')
  expect(text()).toContain(custom.hostname)
})
