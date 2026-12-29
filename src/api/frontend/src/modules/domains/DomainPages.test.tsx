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
import type { DomainZoneListItem, HostnameBinding, TenantDomainZone, WebService } from '../../types'
import { NewZonePage } from './NewZonePage'
import { zoneSections } from './pages'
import { ZoneListPage } from './ZoneListPage'
import { ZonePage } from './ZonePage'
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
let clusterFails: boolean
let createFails: boolean
let root: Root
let container: HTMLDivElement
let liveConnection: FakeConnection
let heldZones: Promise<Response> | undefined
let zoneRows: DomainZoneListItem[]
let zonesFail: boolean
let currentZone: TenantDomainZone
let ownerCount: number
let bindingOwnership: TenantDomainZone['gitOps']
let ownersFail: boolean
/** Why the server refuses to remove the zone. */
let removalRefusal: string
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
        component: ZoneListPage,
        pages: { new: NewZonePage, resource: { component: ZonePage, sections: zoneSections } },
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
        component: () => null,
        pages: {
          new: () => null,
          resource: {
            component: () => null,
            sections: [
              { id: 'overview', label: 'Overview' },
              { id: 'configuration', label: 'Configuration' },
            ],
          },
        },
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
        pages: {
          new: () => null,
          resource: {
            component: () => null,
            sections: [
              { id: 'overview', label: 'Overview' },
              { id: 'configuration', label: 'Configuration' },
            ],
          },
        },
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
  clusterFails = false
  createFails = false
  heldZones = undefined
  zoneRows = [{ ...zone, addressCount: 26 }]
  zonesFail = false
  currentZone = { ...zone }
  ownerCount = 26
  bindingOwnership = null
  ownersFail = false
  removalRefusal = ''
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
    if (url.pathname.endsWith('/cluster') && clusterFails)
      return Promise.resolve(Response.json({ title: 'No answer' }, { status: 503 }))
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
      if (init?.method === 'DELETE')
        return Promise.resolve(
          removalRefusal
            ? Response.json({ code: removalRefusal }, { status: 409 })
            : new Response(null, { status: 204 }),
        )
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
    if (url.pathname.endsWith('/resource-groups'))
      return json({
        items: [{ id: 'group', name: 'Production' }],
        totalCount: 1,
        pageNumber: 1,
        pageSize: 200,
      })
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
  if (path !== window.location.pathname + window.location.search)
    await act(async () => {
      window.history.replaceState(null, '', path)
      window.dispatchEvent(new PopStateEvent('popstate'))
    })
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
const button = (label: string) =>
  [...container.querySelectorAll('button')].find(
    (item) => visible(item) && item.textContent?.trim() === label,
  )

const main = () => container.querySelector('#app-content')!
const rows = () =>
  [...main().querySelectorAll('tbody tr')].map((row) =>
    [...row.querySelectorAll('td')].map((cell) => cell.textContent),
  )
const submit = () =>
  act(async () =>
    container
      .querySelector('form.create-layout')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
const posts = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'POST')
const gitOps = {
  sourceId: 'source',
  sourceUrl: 'https://github.com/pole/declarations',
  blocker: null,
  pendingRemoval: false,
  configurationApplied: true,
}

it('lists who manages each zone and how many addresses it has', async () => {
  zoneRows = [
    { ...zone, addressCount: 26 },
    { ...zone, id: 'git', domain: 'git.apps.test', gitOps, addressCount: 1 },
    { ...zone, id: 'own', domain: 'made.apps.test', kind: 'generated', addressCount: 0 },
  ]
  await render('Viewer')
  expect(rows().map((cells) => cells.slice(0, 3))).toEqual([
    ['company.apps.test', '26', 'This tenant'],
    ['git.apps.test', '1', 'Git'],
    ['made.apps.test', '0', 'vPole'],
  ])
  expect(main().querySelector('a[href="/domains/new"]')).toBeNull()
})

it('keeps the search and the page of the list in the address', async () => {
  zoneRows = Array.from({ length: 10 }, (_, index) => ({
    ...zone,
    id: `zone-${index}`,
    domain: `team-${index}.apps.test`,
    addressCount: index,
  }))
  await render()
  expect(rows()).toHaveLength(8)
  await click('Next page')
  expect(window.location.search).toContain('page=2')
  expect(rows().map(([domain]) => domain)).toEqual(['team-8.apps.test', 'team-9.apps.test'])

  await render('Owner', 'alpha', '/domains?search=TEAM-3')
  expect(rows().map(([domain]) => domain)).toEqual(['team-3.apps.test'])
  // A page that a removal emptied leads to the last one that is left.
  await render('Owner', 'alpha', '/domains?page=9')
  expect(window.location.search).toContain('page=2')
  expect(rows()).toHaveLength(2)
})

it('shows each address with its web service, its state and its group, in pages', async () => {
  await render('Owner', 'alpha', '/domains/zone')
  expect(text()).toContain('api.company.apps.test')
  expect(text()).toContain('Failed')
  const [service, group] = ['Application', 'Production'].map((name) =>
    [...main().querySelectorAll('a')].find((item) => item.textContent === name)!,
  )
  expect(service.pathname).toBe('/web-services/app/configuration')
  expect(group.pathname).toBe('/resource-groups/group')
  await click('Next page')
  expect(window.location.search).toContain('page=2')
  expect(
    fetchMock.mock.calls.some(([url]) => String(url).includes('pageNumber=2&pageSize=8')),
  ).toBe(true)
})

it('names the service and the group also under the address, for a phone', async () => {
  await render('Owner', 'alpha', '/domains/zone')
  const address = main().querySelector('tbody td')!
  expect(address.querySelector('.narrow-only')?.textContent).toBe('Application in Production')
  expect(
    [...main().querySelectorAll('thead .wide-only')].map((heading) => heading.textContent),
  ).toEqual(['Web service', 'Resource group'])
})

it('says which addresses Git manages', async () => {
  bindingOwnership = gitOps
  await render('Owner', 'alpha', '/domains/zone')
  expect(rows()[0].at(-1)).toBe('Git')
})

it('shows zone activity from the zone timeline', async () => {
  await render('Owner', 'alpha', '/domains/zone')
  await click('Activity')
  expect(window.location.pathname).toBe('/domains/zone/activity')
  const request = fetchMock.mock.calls
    .map(([url]) => new URL(String(url), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/audit-records/resource'))
    .at(-1)
  expect(request?.searchParams.get('resourceType')).toBe('pole/domain-zone')
  expect(request?.searchParams.get('resourceId')).toBe(zone.id)
  expect(text()).toContain('ada created the domain zone')
  expect(text()).not.toContain(custom.hostname)
})

it('reserves a zone with a technical name made of its name, and opens it', async () => {
  await render('Owner', 'alpha', '/domains/new')
  await fill('Name', 'Company')
  expect(text()).toContain('company.apps.test')
  expect(text()).toContain('Technical name company.')
  await submit()
  expect(JSON.parse(String(posts()[0][1]!.body))).toEqual({
    label: 'company',
    technicalName: 'company',
  })
  expect(window.location.pathname).toBe('/domains/zone')
})

it('asks for a technical name when the name of the zone gives none', async () => {
  await render('Owner', 'alpha', '/domains/new')
  const more = () => container.querySelector('details')!
  expect(more().open).toBe(false)
  await fill('Name', '2026')
  expect(more().open).toBe(true)
  expect(text()).toContain('vPole cannot make one from this name, so choose it.')
  await submit()
  expect(posts()).toHaveLength(0)
  await fill('Technical name', 'year-2026')
  await submit()
  expect(JSON.parse(String(posts()[0][1]!.body))).toEqual({
    label: '2026',
    technicalName: 'year-2026',
  })
})

it('asks for a technical name also when the cluster cannot be read', async () => {
  clusterFails = true
  await render('Owner', 'alpha', '/domains/new')
  await fill('Name', '2026')
  await submit()
  expect(posts()).toHaveLength(0)
  expect(container.querySelector('details')!.open).toBe(true)
  expect(field('Technical name').getAttribute('aria-invalid')).toBe('true')
})

it('says at the name that it is taken, but not by whom, and stores no draft', async () => {
  createFails = true
  await render('Owner', 'alpha', '/domains/new')
  await fill('Name', 'company')
  await submit()
  expect(field('Name').closest('label')?.textContent).toContain('This name is taken already.')
  expect(text()).not.toContain('foreign-private-canary')
  expect(field('Name').value).toBe('company')
  expect(JSON.stringify(localStorage)).not.toContain('company')
})

it('reserves no zone while new applications are paused', async () => {
  paused = true
  await render('Owner', 'alpha', '/domains/new')
  expect(text()).toContain('New applications are paused')
  expect(text()).not.toContain('The cluster has no public access')
  expect(container.querySelector('fieldset')!.disabled).toBe(true)
})

it('reserves no zone without public access, and says who can configure it', async () => {
  targetAvailable = false
  await render('Owner', 'alpha', '/domains/new')
  await fill('Name', 'company')
  expect(text()).toContain('The cluster has no public access, so no zone can be reserved.')
  expect(text()).toContain('Ask a platform administrator')
  await submit()
  expect(posts()).toHaveLength(0)
})

it('keeps a draft when the credentials are refreshed and sends the new ones', async () => {
  await render('Owner', 'alpha', '/domains/new')
  expect(requiredLabels(container)).toEqual(['Name'])
  await fill('Name', 'draft')
  await render('Owner', 'alpha', '/domains/new', 'fresh')
  expect(field('Name').value).toBe('draft')
  await submit()
  expect(new Headers(posts()[0][1]?.headers).get('Authorization')).toBe('Bearer fresh')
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
const removals = () =>
  fetchMock.mock.calls.filter(
    ([url, init]) => String(url).endsWith('/domain-zones/zone') && init?.method === 'DELETE',
  )
const dialog = () => container.querySelector('dialog[open]')
const confirmation = () =>
  [...dialog()!.querySelectorAll('button')].find((item) => item.textContent === 'Remove zone')!
const openRemoval = async () => {
  await click('More actions')
  await act(async () =>
    [...container.querySelectorAll<HTMLElement>('[role=menuitem]')]
      .find((item) => item.textContent === 'Remove zone')!
      .click(),
  )
}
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
    pageSize: 8,
  }
}
async function removableZone() {
  vi.useFakeTimers()
  ownerCount = 0
  await render('Owner', 'alpha', '/domains/zone', 'token', true)
  await act(async () => vi.advanceTimersByTimeAsync(500))
}

it('says how many addresses keep a zone in use, and where to remove them', async () => {
  await render('Owner', 'alpha', '/domains/zone')
  await openRemoval()
  expect(dialog()?.textContent).toContain('26 addresses use this zone.')
  expect(dialog()?.textContent).toContain('in the section Configuration of the web services')
  expect(confirmation().disabled).toBe(true)
  await click('Remove zone')
  expect(removals()).toHaveLength(0)
})

it.each(['zone', 'owners', 'both'] as const)(
  'removes the zone while a held %s read refreshes the page, and returns to the list',
  async (heldRead) => {
    await removableZone()
    const zoneRead = deferred<Response>()
    const ownerRead = deferred<Response>()
    if (heldRead !== 'owners') heldZone = zoneRead.promise
    if (heldRead !== 'zone') heldOwners = ownerRead.promise
    await domainHint()
    await openRemoval()
    expect(dialog()?.textContent).toContain('No address uses this zone.')
    await click('Remove zone')
    expect(removals()).toHaveLength(1)
    const [url, command] = removals()[0]
    expect(String(url)).toBe('http://localhost/api/v1/domain-zones/zone')
    expect(new Headers(command?.headers).get('X-Pole-Tenant-ID')).toBe('alpha')
    expect(new Headers(command?.headers).get('Authorization')).toBe('Bearer token')
    expect(window.location.pathname).toBe('/domains')
    expect(container.textContent).toContain('company.apps.test is not reserved any more.')
    heldZone = undefined
    heldOwners = undefined
    await act(async () => {
      zoneRead.resolve(new Response(JSON.stringify(currentZone)))
      ownerRead.resolve(new Response(JSON.stringify(ownerSnapshot())))
    })
  },
)

it('does not claim that a zone is unused when its addresses cannot be read', async () => {
  await removableZone()
  await openRemoval()
  ownersFail = true
  await domainHint()
  expect(dialog()?.textContent).not.toContain('No address uses this zone.')
  expect(dialog()?.textContent).toContain('It is not known now whether an address uses this zone.')
  // The server decides, and its refusal names the reason.
  removalRefusal = 'domains.zone.delete.has-hostname-bindings'
  ownersFail = false
  ownerCount = 1
  await click('Remove zone')
  expect(removals()).toHaveLength(1)
  expect(dialog()?.textContent).toContain('An address uses this zone. Remove its addresses first')
  expect(dialog()?.textContent).toContain('One address uses this zone.')
  expect(confirmation().disabled).toBe(true)
})

it('blocks an open removal when an address was added meanwhile', async () => {
  await removableZone()
  await openRemoval()
  ownerCount = 1
  await domainHint()
  expect(dialog()?.textContent).toContain('One address uses this zone.')
  expect(confirmation().disabled).toBe(true)
})

it.each([
  ['vPole keeps the zone for itself', { kind: 'generated' }],
  ['Git manages the zone', { gitOps }],
])('closes an open removal when %s', async (_, change) => {
  await removableZone()
  await openRemoval()
  currentZone = { ...currentZone, ...change }
  await domainHint()
  expect(dialog()).toBeNull()
  expect(button('More actions')).toBeUndefined()
})

it('offers no removal without the permission, and forgets the question in another tenant', async () => {
  ownerCount = 0
  await render('Owner', 'alpha', '/domains/zone')
  await openRemoval()
  await render('Viewer', 'alpha', '/domains/zone')
  expect(dialog()).toBeNull()
  expect(button('More actions')).toBeUndefined()
  await render('Owner', 'beta', '/domains/zone')
  expect(dialog()).toBeNull()
  expect(removals()).toHaveLength(0)
})

it('says that Git manages a zone and offers no removal that Git would undo', async () => {
  currentZone = { ...zone, gitOps }
  ownerCount = 0
  await render('Owner', 'alpha', '/domains/zone')
  expect(text()).toContain('Git manages this configuration.')
  expect(button('More actions')).toBeUndefined()
})
