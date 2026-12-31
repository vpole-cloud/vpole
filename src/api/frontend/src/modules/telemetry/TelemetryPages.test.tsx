// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { deferred, jsonResponse, strictFetch } from '../../test/http'
import { inMenu } from '../../test/inMenu'
import { observed, reread } from '../../test/observedPage'
import { accessFor } from '../../test/permissionCatalog'
import { TestAppShell } from '../../test/tenantAccess'
import { overrideTenantAccess, withTenantAccess } from '../../test/tenantAccessFetch'
import type { TenantRole } from '../../types'
import { guideModule } from '../guide/GuideModule'
import { DestinationListPage } from './DestinationListPage'
import { DestinationPage } from './DestinationPage'
import { NewDestinationPage } from './NewDestinationPage'
import { destinationSections } from './pages'
import { telemetryModule } from './TelemetryModule'
import { reasonTexts } from './texts'
import type {
  TelemetryDeliveryState,
  TelemetryDestination,
  TelemetryDestinationUser,
  TelemetryReason,
  TelemetrySignalState,
} from './types'

const place = (id: string, resourceType: string, label: string) => ({
  id,
  views: [
    {
      id,
      label,
      path: `/${id}`,
      navigation: inMenu,
      component: () => null,
      pages: {
        new: () => null,
        resource: { component: () => null, sections: destinationSections },
      },
      access: 'tenant' as const,
    },
  ],
  resourceTypes: [{ id: resourceType, label, viewId: id }],
})
const registry = createAppRegistry([
  guideModule,
  {
    ...telemetryModule,
    views: telemetryModule.views.map((view) => ({
      ...view,
      component: observed(DestinationListPage),
      pages: {
        new: observed(NewDestinationPage),
        resource: { component: observed(DestinationPage), sections: destinationSections },
      },
    })),
  },
  place('secrets', 'pole/secret', 'Secrets'),
  place('resource-groups', 'pole/resource-group', 'Resource groups'),
  place('web-services', 'pole/web-service', 'Web service'),
])

const ago = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
const signal = (changes: Partial<TelemetrySignalState> = {}): TelemetrySignalState => ({
  state: 'Delivering',
  reason: null,
  sinceUtc: ago(100),
  lastAcceptedAtUtc: ago(0),
  ...changes,
})
const delivery = (changes: Partial<TelemetryDeliveryState> = {}): TelemetryDeliveryState => ({
  state: 'Delivering',
  reason: null,
  sinceUtc: ago(100),
  checkedAtUtc: ago(0),
  logs: signal(),
  metrics: null,
  traces: signal({ state: 'NoData', sinceUtc: null, lastAcceptedAtUtc: null }),
  ...changes,
})
const failing = (reason: TelemetryReason) => {
  const why = { state: 'Failing' as const, reason, sinceUtc: ago(5) }
  return delivery({ ...why, logs: signal({ ...why, lastAcceptedAtUtc: ago(6) }) })
}
const unused = delivery({
  state: 'NotUsed',
  sinceUtc: null,
  checkedAtUtc: ago(60),
  logs: null,
  traces: null,
})
const initial = (): TelemetryDestination => ({
  id: 'main',
  name: 'main-otlp',
  resourceGroupId: 'apps',
  isolationScopeId: 'scope',
  settings: {
    kind: 'External',
    endpoint: 'https://otlp.example.net/otlp',
    protocol: 'HttpProtobuf',
    headers: [{ name: 'Authorization', value: { secretId: 'token', key: 'authorization' } }],
    tls: { mode: 'SystemTrust' },
  },
  revision: 3,
  createdAtUtc: ago(1000),
  updatedAtUtc: ago(1000),
  delivery: delivery(),
  usedBy: { groupDefaults: 1, firstGroupIds: ['apps'], resources: 1, hiddenUsers: false },
  gitOps: null,
})
const free = { groupDefaults: 0, firstGroupIds: [], resources: 0, hiddenUsers: false }
const gitOps = {
  sourceId: 'source',
  sourceUrl: 'https://github.com/pole/declarations',
  blocker: null,
  pendingRemoval: false,
  configurationApplied: true,
}
const secret = (id: string, changes: Record<string, unknown> = {}) => ({
  id,
  name: `${id}-secret`,
  resourceGroupId: 'apps',
  isolationScopeId: 'scope',
  lifecycle: 'Active',
  keyNames: ['authorization'],
  ...changes,
})

let root: Root
let container: HTMLDivElement
let destination: TelemetryDestination
let destinations: TelemetryDestination[]
let users: TelemetryDestinationUser[]
let secrets: ReturnType<typeof secret>[]
let refusal: { status: number; body: Record<string, unknown> } | undefined
let failRead: boolean
let held: Promise<void> | undefined
const requests = strictFetch()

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
  vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) =>
    window.setTimeout(() => callback(0)),
  )
  localStorage.clear()
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  destination = initial()
  destinations = [destination]
  users = [
    {
      kind: 'GroupDefault',
      resourceGroupId: 'apps',
      signals: { logs: true, metrics: false, traces: true },
    },
    {
      kind: 'Resource',
      resourceType: 'pole/web-service',
      resourceId: 'checkout-id',
      name: 'checkout',
      resourceGroupId: 'data',
      signals: { logs: true, metrics: false, traces: false },
    },
  ]
  secrets = [
    secret('token'),
    secret('other', { keyNames: ['one', 'two'] }),
    secret('elsewhere', { resourceGroupId: 'data' }),
    secret('scoped', { isolationScopeId: 'second' }),
    secret('managed', { managedBy: { resourceType: 'pole/postgresql' } }),
  ]
  refusal = undefined
  failRead = false
  held = undefined
  requests.reset()
  requests.fetch.mockImplementation(async (input, init) => {
    const url = new URL(String(input), 'http://localhost')
    const path = url.pathname.replace('/api/v1', '')
    const method = init?.method ?? 'GET'
    const paged = (items: unknown[]) => ({
      items,
      totalCount: items.length,
      pageNumber: Number(url.searchParams.get('pageNumber') ?? 1),
      pageSize: Number(url.searchParams.get('pageSize') ?? 20),
    })
    if (method !== 'GET') {
      await held
      if (refusal) return jsonResponse(refusal.body, refusal.status)
      const body = init?.body ? JSON.parse(String(init.body)) : {}
      if (method === 'POST' && path === '/telemetry/destinations') {
        destination = { ...initial(), ...body, id: 'created', usedBy: free, delivery: unused }
        return jsonResponse(destination, 201)
      }
      if (method === 'PUT' && path === '/telemetry/destinations/main') {
        // As the server does it: one way to write an address, and no new version without a change.
        const settings = { ...body.settings, endpoint: body.settings.endpoint.replace(/\/$/, '') }
        if (JSON.stringify(settings) !== JSON.stringify(destination.settings))
          destination = { ...destination, settings, revision: destination.revision + 1 }
        return jsonResponse(destination)
      }
      if (method === 'DELETE' && path === '/telemetry/destinations/main') {
        destinations = []
        return new Response(null, { status: 204 })
      }
      if (method === 'POST' && path === '/secrets/')
        return jsonResponse({ id: 'fresh', revision: 1 }, 201)
      return requests.unhandled(input, init)
    }
    if (path === '/telemetry/destinations')
      return failRead
        ? jsonResponse({ title: 'No answer' }, 503)
        : jsonResponse(paged(destinations))
    if (/^\/telemetry\/destinations\/[^/]+\/users$/.test(path))
      return jsonResponse({
        visible: paged(users),
        hiddenUsers: destination.usedBy?.hiddenUsers ?? false,
      })
    if (path === `/telemetry/destinations/${destination.id}`)
      return failRead ? jsonResponse({ title: 'No answer' }, 503) : jsonResponse(destination)
    if (path.startsWith('/telemetry/destinations/')) return jsonResponse({ title: 'None' }, 404)
    if (path === '/secrets/') return jsonResponse({ items: secrets, nextCursor: null })
    if (path === '/resource-groups' || path === '/resource-groups/')
      return jsonResponse(
        paged([
          { id: 'apps', name: 'Applications' },
          { id: 'data', name: 'Customer data' },
        ]),
      )
    if (path === '/resource-groups/apps/isolation-scopes')
      return jsonResponse([
        { id: 'scope', name: 'default', isDefault: true, lifecycle: 'active' },
        { id: 'second', name: 'strict', isDefault: false, lifecycle: 'active' },
      ])
    if (path === '/resource-groups/data/isolation-scopes')
      return jsonResponse([
        { id: 'data-scope', name: 'default', isDefault: true, lifecycle: 'active' },
      ])
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(requests.fetch))
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  overrideTenantAccess('alpha')
  requests.verify()
  vi.unstubAllGlobals()
  vi.useRealTimers()
})

async function open(path: string, role: TenantRole = 'Member') {
  window.history.replaceState({}, '', path)
  const tenant = { id: 'alpha', name: 'Alpha', role, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'http://localhost', token: 'token' }}
        auth={{ userId: 'user', isPlatformAdmin: false, logout: () => {} }}
        tenants={{
          items: [tenant],
          activeTenant: tenant,
          activeTenantId: 'alpha',
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
}
/** Leaves out permissions that the role would have. */
const withoutPermissions = (...ids: string[]) => {
  const access = accessFor('alpha', 'Member')
  overrideTenantAccess('alpha', {
    ...access,
    resourceGroups: {
      all: access.resourceGroups.all.filter((id) => !ids.includes(id)),
      groups: {},
    },
  })
}
const shown = (element: Element) => !element.closest('[hidden]')
const main = () => container.querySelector('#app-content')!
const scope = () => container.querySelector('dialog[open]') ?? main()
const text = () => scope().textContent ?? ''
const control = (name: string) =>
  [...scope().querySelectorAll<HTMLElement>('button, a, [role="menuitem"]')].find(
    (item) =>
      shown(item) && (item.textContent === name || item.getAttribute('aria-label') === name),
  )
const click = (name: string) =>
  act(async () => {
    const found = control(name)
    if (!found) throw new Error(`Missing action ${name}`)
    found.click()
  })
const field = (name: string, index = 0) => {
  const found = [...scope().querySelectorAll('label')].filter(
    (label) => shown(label) && label.querySelector('.field__label')?.textContent === name,
  )[index]
  if (!found) throw new Error(`Missing field ${name}`)
  return found.querySelector<HTMLInputElement | HTMLSelectElement>('input, select')!
}
const fill = (name: string, value: string, index = 0) =>
  act(async () => {
    const input = field(name, index)
    const select = input instanceof HTMLSelectElement
    const prototype = select ? HTMLSelectElement.prototype : HTMLInputElement.prototype
    Object.getOwnPropertyDescriptor(prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event(select ? 'change' : 'input', { bubbles: true }))
  })
const choose = (name: string) =>
  act(async () => {
    const radio = [...main().querySelectorAll('label')].find(
      (label) => shown(label) && label.textContent?.startsWith(name),
    )
    radio!.querySelector('input')!.click()
  })
const submit = (selector: string) =>
  act(async () => {
    const form = container.querySelector(selector)!
    form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    // The focus moves after the next frame.
    await new Promise((resolve) => window.setTimeout(resolve))
  })
const create = () => submit('form.create-layout')
const save = () => submit('.settings__form')
const options = (name: string, index = 0) =>
  [...field(name, index).querySelectorAll('option')].map((option) => option.textContent)
const writes = () =>
  requests.fetch.mock.calls
    .filter(([, init]) => init?.method && init.method !== 'GET')
    .map(([input, init]) => ({
      method: init!.method,
      path: String(input).replace('http://localhost/api/v1', ''),
      body: init!.body ? JSON.parse(String(init!.body)) : undefined,
    }))
const rows = () =>
  [...main().querySelectorAll('tbody tr')].map((row) =>
    [...row.querySelectorAll('td')].map((cell) =>
      [...cell.childNodes]
        .filter((node) => !(node instanceof Element && node.matches('.narrow-only')))
        .map((node) => node.textContent)
        .join(' | '),
    ),
  )

it('lists where data goes, who sends it and whether it arrives', async () => {
  destinations = [
    destination,
    { ...initial(), id: 'bad', name: 'bad-otlp', delivery: failing('NoAnswer') },
    { ...initial(), id: 'odd', name: 'odd-otlp', delivery: failing('Unknown') },
    {
      ...initial(),
      id: 'hidden',
      name: 'hidden-otlp',
      usedBy: { ...free, hiddenUsers: true },
      delivery: delivery({ checkedAtUtc: ago(45) }),
    },
    { ...initial(), id: 'new', name: 'new-otlp', usedBy: free, delivery: unused },
  ]
  await open('/telemetry', 'Viewer')
  const [good, bad, odd, hidden, fresh] = rows()
  expect(good).toEqual([
    'main-otlp | https://otlp.example.net/otlp',
    'Applications',
    'Default of Applications, 1 service',
    'Delivering',
  ])
  expect(bad[3]).toMatch(/^Failing \| No answer since /)
  expect(odd[3]).toMatch(/^Failing \| Unknown reason, since /)
  expect(hidden[2]).toBe('Groups that you cannot see')
  expect(hidden[3]).toMatch(/^Delivering at .* \| State is 45 minutes old$/)
  expect(fresh.slice(2)).toEqual(['Nothing yet', 'Not used'])
  expect(control('New destination')).toBeUndefined()
})

it('keeps the page of the list in the address, and offers a new destination to a writer', async () => {
  await open('/telemetry?page=1&pageSize=50')
  expect(control('New destination')?.getAttribute('href')).toBe('/telemetry/new')
  const read = requests.fetch.mock.calls.map(([input]) => String(input))
  expect(read.some((url) => url.endsWith('/destinations?pageNumber=1&pageSize=50'))).toBe(true)
})

it('explains an empty list and a failed one', async () => {
  destinations = []
  await open('/telemetry')
  expect(text()).toContain('No destinations yet')
  expect(text()).toContain('A destination receives logs, metrics and traces')
  expect(control('New destination')).toBeDefined()
})

it('does not call a list empty that could not be read', async () => {
  failRead = true
  await open('/telemetry')
  expect(text()).toContain('Destinations could not be loaded')
  expect(text()).not.toContain('No destinations yet')
})

it('shows the state of each signal that somebody sends', async () => {
  await open('/telemetry/main')
  expect(rows()).toEqual([
    ['Logs', 'Delivering', 'less than a minute ago'],
    ['Traces', 'No data yet', 'Nothing yet with these settings'],
  ])
  expect(main().querySelector('.ui-notice--error')).toBeNull()
  const card = main().querySelector('[aria-label="Used by"]')!
  expect(card.textContent).toContain(
    'ApplicationsResource group, default for its servicesLogsTraces',
  )
  expect(card.textContent).toContain('checkoutWeb service in Customer dataLogs')
  expect(main().querySelector('[aria-label="Connection"]')!.textContent).toContain(
    'Authorization from token-secret',
  )
})

it.each(Object.keys(reasonTexts) as TelemetryReason[])(
  'explains the reason %s and offers what helps',
  async (reason) => {
    destination.delivery = failing(reason)
    await open('/telemetry/main')
    const notice = main().querySelector('.ui-notice--error')!
    expect(notice.textContent).toContain(reasonTexts[reason].title)
    const action = notice.querySelector('a, button')
    const expected = {
      edit: ['Edit', '/telemetry/main/configuration'],
      'open-secret': ['Open secret', '/secrets/token'],
      'restore-access': ['Restore access', null],
    }
    const wanted = reasonTexts[reason].action
    expect([action?.textContent, action?.getAttribute('href') ?? null]).toEqual(
      wanted ? expected[wanted] : [undefined, null],
    )
  },
)

it('offers a reader nothing that they may not do', async () => {
  destination.delivery = failing('SecretNotReadable')
  await open('/telemetry/main', 'Viewer')
  expect(text()).toContain('The access of this destination to token-secret was removed.')
  expect(control('Restore access')).toBeUndefined()
  expect(control('Edit')).toBeUndefined()
  expect(control('More actions')).toBeUndefined()
})

it('restores the access to the secrets by saving the same settings', async () => {
  destination.delivery = failing('SecretNotReadable')
  await open('/telemetry/main')
  await click('Restore access')
  expect(writes()).toEqual([
    {
      method: 'PUT',
      path: '/telemetry/destinations/main',
      body: { expectedRevision: 3, settings: initial().settings },
    },
  ])
  expect(container.textContent).toContain('main-otlp can read its secrets again.')
})

it('says how old the last known state is, without a notice about now', async () => {
  destination.delivery = { ...failing('NoAnswer'), checkedAtUtc: ago(45) }
  await open('/telemetry/main')
  expect(text()).toContain('45 minutes ago.')
  expect(text()).toContain('vPole cannot read the collector now. Data may still arrive.')
  expect(main().querySelector('.ui-notice--error')).toBeNull()
  expect(main().querySelector('.status--danger')).toBeNull()
})

it('says how to use a destination that nobody uses', async () => {
  destination = { ...destination, usedBy: free, delivery: unused }
  await open('/telemetry/main')
  expect(text()).toContain('Who should send data here?')
  expect(control('Make it the default of Applications')?.getAttribute('href')).toBe(
    '/resource-groups/apps/telemetry?destination=main',
  )
  expect(control('Choose it on the page of the service')?.getAttribute('href')).toBe(
    '/web-services',
  )
  expect(main().querySelector('[aria-label="Delivery"]')).toBeNull()
  expect(main().querySelector('[aria-label="Used by"]')).toBeNull()
})

it('offers no link to the default of the group to a reader who may not change it', async () => {
  destination = { ...destination, usedBy: free, delivery: unused }
  await open('/telemetry/main', 'Viewer')
  expect(text()).toContain('Make it the default of the group.')
  expect(control('Make it the default of Applications')).toBeUndefined()
})

it('keeps the last known data when a later read fails', async () => {
  await open('/telemetry/main')
  failRead = true
  await reread()
  expect(text()).toContain('The last known data is shown.')
  expect(text()).toContain('main-otlp')
})

it('says that a destination does not exist', async () => {
  await open('/telemetry/none')
  expect(text()).toContain('Telemetry')
  expect(main().querySelector('h1')!.textContent).toMatch(/not found|does not/i)
})

it('saves only a confirmed change and says what it means for the secrets', async () => {
  await open('/telemetry/main/configuration')
  await fill('OTLP endpoint', 'https://eu.otlp.example.net/otlp')
  expect(text()).toContain('was https://otlp.example.net/otlp')
  expect(text()).toContain('1 change Endpoint. The secret values also go to the new address.')
  expect(writes()).toEqual([])
  await save()
  expect(writes()).toEqual([
    {
      method: 'PUT',
      path: '/telemetry/destinations/main',
      body: {
        expectedRevision: 3,
        settings: { ...initial().settings, endpoint: 'https://eu.otlp.example.net/otlp' },
      },
    },
  ])
  expect(main().querySelector('.save-bar')).toBeNull()
  expect(field('OTLP endpoint').value).toBe('https://eu.otlp.example.net/otlp')
})

it('keeps a draft while the reader looks at another section', async () => {
  await open('/telemetry/main/configuration')
  await fill('OTLP endpoint', 'https://eu.otlp.example.net')
  await click('Overview')
  expect(control('Configuration ●, unsaved changes')).toBeDefined()
  await click('Configuration ●, unsaved changes')
  expect(field('OTLP endpoint').value).toBe('https://eu.otlp.example.net')
})

it('asks which value to keep when somebody else changed the same setting', async () => {
  await open('/telemetry/main/configuration')
  await fill('OTLP endpoint', 'https://mine.example.net')
  destination = {
    ...destination,
    revision: 4,
    settings: { ...destination.settings, endpoint: 'https://theirs.example.net' },
  }
  await reread()
  expect(text()).toContain('Somebody changed this to “https://theirs.example.net”')
  await save()
  expect(writes()).toEqual([])
  await click('Keep mine')
  await save()
  expect(writes()[0].body).toMatchObject({
    expectedRevision: 4,
    settings: { endpoint: 'https://mine.example.net' },
  })
})

it('stays usable when the server finds nothing changed', async () => {
  await open('/telemetry/main/configuration')
  await fill('OTLP endpoint', 'https://otlp.example.net/otlp/')
  await save()
  expect(writes()).toHaveLength(1)
  expect(container.textContent).toContain('Nothing changed. main-otlp already has these settings.')
  expect(text()).not.toContain('This page is loading the new version')
  expect(field('OTLP endpoint').value).toBe('https://otlp.example.net/otlp')
  expect(field('OTLP endpoint').matches(':disabled')).toBe(false)
  expect(main().querySelector('.save-bar')).toBeNull()
})

it('keeps the changes when the server has a newer version', async () => {
  await open('/telemetry/main/configuration')
  await choose('gRPC')
  await fill('OTLP endpoint', 'https://otlp.example.net:4317')
  refusal = {
    status: 409,
    body: { code: 'telemetry.destination-revision-conflict', title: 'Changed' },
  }
  await save()
  expect(text()).toContain('Somebody else changed the destination, so nothing was saved.')
  expect(field('OTLP endpoint').value).toBe('https://otlp.example.net:4317')
})

it('shows a refusal of the server beside the setting that it is about', async () => {
  await open('/telemetry/main/configuration')
  await fill('Header', 'Host')
  refusal = {
    status: 400,
    body: {
      title: 'Validation failed',
      errors: { 'Body.Settings.external.Headers': ['The exporter reserves this header.'] },
    },
  }
  await save()
  const headers = main().querySelector('[role="group"][aria-label="Headers"]')!
  expect(headers.textContent).toContain('The exporter reserves this header.')
  await fill('Header', 'X-Key')
  expect(text()).not.toContain('The exporter reserves this header.')
})

it('does not send an incomplete connection, and goes to the first problem', async () => {
  await open('/telemetry/main/configuration')
  await fill('OTLP endpoint', 'otlp.example.net')
  await save()
  expect(writes()).toEqual([])
  expect(text()).toContain('Enter a whole address')
  expect(document.activeElement).toBe(field('OTLP endpoint'))
})

it('removes the headers together with the encryption, and says so before', async () => {
  await open('/telemetry/main/configuration')
  await fill('OTLP endpoint', 'http://otlp.example.net/otlp')
  expect(text()).toContain('The data is not encrypted.')
  expect(text()).toContain('Saving removes Authorization.')
  expect(text()).toContain('2 changes Endpoint, Headers')
  await save()
  expect(writes()[0].body.settings).toMatchObject({ headers: [], tls: { mode: 'Insecure' } })
})

it('explains why a writer without access to the secret cannot change the destination', async () => {
  withoutPermissions('pole/secrets.write')
  await open('/telemetry/main/configuration')
  expect(text()).toContain('You cannot change this destination.')
  expect(text()).toContain('It uses the secret token-secret')
  expect(main().querySelector('input, select')).toBeNull()
})

it('lets a writer without access to secrets change a destination that uses none', async () => {
  withoutPermissions('pole/secrets.write')
  destination.settings.headers = []
  await open('/telemetry/main/configuration')
  expect(field('OTLP endpoint')).toBeDefined()
  expect(text()).toContain('your access does not allow using the secrets of this group')
  expect(control('New secret')).toBeUndefined()
  expect(text()).not.toContain('Own certificate authority')
})

it('leaves a destination that Git manages to Git', async () => {
  destination = { ...destination, gitOps, usedBy: free, delivery: unused }
  await open('/telemetry/main/configuration')
  expect(text()).toContain('Git manages this configuration.')
  expect(main().querySelector('input, select')).toBeNull()
  expect(control('More actions')).toBeUndefined()
})

it('deletes a destination that nobody uses and names the secret that stays', async () => {
  destination = { ...destination, usedBy: free, delivery: unused }
  await open('/telemetry/main')
  await click('More actions')
  await click('Delete destination')
  expect(text()).toContain('Delete main-otlp?')
  expect(text()).toContain('stops reading the secret token-secret.')
  await click('Delete destination')
  expect(writes()).toEqual([
    {
      method: 'DELETE',
      path: '/telemetry/destinations/main?expectedRevision=3',
      body: undefined,
    },
  ])
  expect(window.location.pathname).toBe('/telemetry')
  expect(container.textContent).toContain('main-otlp was deleted.')
})

it('says who has to choose another destination before the deletion', async () => {
  destination.usedBy!.hiddenUsers = true
  await open('/telemetry/main')
  await click('More actions')
  await click('Delete destination')
  expect(text()).toContain('main-otlp is in use')
  expect(text()).toContain('checkout')
  expect(text()).toContain('It is also used in groups that you cannot see.')
  expect(control('Delete destination')).toBeUndefined()
  await click('Close')
  expect(container.querySelector('dialog')).toBeNull()
})

it('says that only hidden groups use a destination', async () => {
  destination.usedBy = { ...free, hiddenUsers: true }
  await open('/telemetry/main')
  await click('More actions')
  await click('Delete destination')
  expect(text()).toContain('Only groups that you cannot see use it.')
})

it('shows the new user when a service chose the destination during the question', async () => {
  destination = { ...destination, usedBy: free, delivery: unused }
  await open('/telemetry/main')
  await click('More actions')
  await click('Delete destination')
  refusal = { status: 409, body: { code: 'telemetry.destination-in-use', title: 'In use' } }
  destination = { ...destination, usedBy: { ...free, resources: 1 } }
  await click('Delete destination')
  expect(text()).toContain('main-otlp is in use')
})

it('creates a destination with a header from a secret of its group and scope', async () => {
  await open('/telemetry/new')
  await fill('Name', 'eu-otlp')
  await fill('OTLP endpoint', ' https://otlp.example.net/otlp ')
  await click('Add header')
  expect(field('Header').value).toBe('Authorization')
  expect(options('Secret')).toEqual(['Select a secret', 'other-secret', 'token-secret'])
  await fill('Secret', 'token')
  expect(field('Key').value).toBe('authorization')
  expect(text()).toContain('vPole reads the key authorization of token-secret.')
  await create()
  expect(writes()).toEqual([
    {
      method: 'POST',
      path: '/telemetry/destinations',
      body: {
        name: 'eu-otlp',
        resourceGroupId: 'apps',
        isolationScopeId: 'scope',
        settings: initial().settings,
      },
    },
  ])
  expect(window.location.pathname).toBe('/telemetry/created')
})

it('forgets the chosen secrets with another group, and keeps the names of the headers', async () => {
  await open('/telemetry/new')
  await click('Add header')
  await fill('Secret', 'token')
  await fill('Resource group', 'data')
  expect(field('Header').value).toBe('Authorization')
  expect(field('Secret').value).toBe('')
  expect(options('Secret')).toEqual(['No secret here yet'])
})

it('creates a destination without headers in a group where the reader may use no secrets', async () => {
  const member = accessFor('alpha', 'Member')
  const granted = member.resourceGroups.all
  overrideTenantAccess('alpha', {
    ...member,
    resourceGroups: {
      all: [],
      groups: { apps: granted, data: granted.filter((id) => id !== 'pole/secrets.write') },
    },
  })
  await open('/telemetry/new')
  await fill('Name', 'eu-otlp')
  await fill('OTLP endpoint', 'https://otlp.example.net')
  await click('Add header')
  await fill('Resource group', 'data')
  expect(text()).toContain('your access does not allow using the secrets of this group')
  await create()
  expect(writes()).toHaveLength(1)
  expect(writes()[0].body).toMatchObject({
    resourceGroupId: 'data',
    settings: { headers: [], tls: { mode: 'SystemTrust' } },
  })
})

it('says at the certificate authority that its secret is not available', async () => {
  destination.settings = {
    ...destination.settings,
    headers: [],
    tls: { mode: 'CustomCa', certificate: { secretId: 'token', key: 'authorization' } },
  }
  await open('/telemetry/main/configuration')
  await fill('Secret', 'other')
  await fill('Key', 'one')
  refusal = {
    status: 409,
    body: { code: 'telemetry.destination-secret-unavailable', title: 'Unavailable' },
  }
  await save()
  const [, headers, certificates] = main().querySelectorAll('.settings-section')
  expect(certificates.textContent).toContain('is not available any more')
  expect(headers.textContent).not.toContain('is not available any more')
})

it('keeps the certificates open while the reader corrects a refused one', async () => {
  await open('/telemetry/new')
  await fill('Name', 'new-otlp')
  await fill('OTLP endpoint', 'https://otlp.example.net')
  await fill('Resource group', 'apps')
  const more = () =>
    [...main().querySelectorAll('details')].find((item) =>
      item.textContent?.includes('More settings'),
    )!
  const toggle = () => act(async () => more().querySelector('summary')!.click())
  await toggle()
  await choose('Own certificate authority')
  await fill('Secret', 'token')
  await toggle()
  refusal = { status: 409, body: { code: 'telemetry.destination-secret-unavailable' } }
  await create()
  expect(more().open).toBe(true)
  expect(more().textContent).toContain('is not available any more')
  await fill('Secret', 'other')
  expect(more().textContent).not.toContain('is not available any more')
  expect(more().open).toBe(true)
})

it('links no secret that the reader cannot see', async () => {
  destination.delivery = failing('CredentialsRejected')
  secrets = []
  await open('/telemetry/main')
  expect(text()).toContain(reasonTexts.CredentialsRejected.title)
  expect(control('Open secret')).toBeUndefined()
})

it('offers the secrets of the chosen isolation scope', async () => {
  await open('/telemetry/new')
  await click('Add header')
  await act(async () => main().querySelector<HTMLElement>('summary')!.click())
  await fill('Isolation scope', 'second')
  expect(options('Secret')).toEqual(['Select a secret', 'scoped-secret'])
})

it('says beside the name that it is taken', async () => {
  await open('/telemetry/new')
  await fill('Name', 'main-otlp')
  await fill('OTLP endpoint', 'https://otlp.example.net')
  refusal = { status: 409, body: { code: 'telemetry.destination-name-exists', title: 'Exists' } }
  await create()
  expect(field('Name').closest('label')!.textContent).toContain(
    'This tenant already has a destination with this name.',
  )
  await fill('Name', 'second-otlp')
  expect(text()).not.toContain('already has a destination')
})

it('does not let a reader create a destination', async () => {
  await open('/telemetry/new', 'Viewer')
  expect(text()).toContain('Your tenant access cannot create this resource.')
})

const openSecretDialog = async () => {
  await open('/telemetry/new')
  await click('Add header')
  await click('New secret')
  await fill('Name', 'fresh-secret')
  await fill('Value', 'Bearer something')
}

it('shows the value of a new header on demand, in one line', async () => {
  await openSecretDialog()
  expect(field('Value').type).toBe('password')
  await click('Show value')
  expect(field('Value')).toMatchObject({ type: 'text', value: 'Bearer something' })
  await click('Hide value')
  expect(field('Value').type).toBe('password')
})

it('creates a secret without leaving the form, and selects it', async () => {
  await openSecretDialog()
  await submit('dialog form')
  expect(writes()).toEqual([
    {
      method: 'POST',
      path: '/secrets/',
      body: {
        name: 'fresh-secret',
        purpose: 'Header of a telemetry destination',
        resourceGroup: 'Applications',
        isolationScope: 'default',
        values: { authorization: 'Bearer something' },
      },
    },
  ])
  expect(container.querySelector('dialog')).toBeNull()
  expect(field('Secret').querySelector('option:checked')!.textContent).toBe('fresh-secret')
  expect(field('Key').value).toBe('authorization')
  expect(document.activeElement).toBe(field('Secret'))
  expect(container.innerHTML).not.toContain('Bearer something')
})

it('moves the focus to a new secret only once', async () => {
  await openSecretDialog()
  await submit('dialog form')
  expect(document.activeElement).toBe(field('Secret'))
  await act(async () => field('OTLP endpoint').focus())
  await fill('OTLP endpoint', 'http://otlp.example.net')
  await fill('OTLP endpoint', 'https://otlp.example.net')
  expect(field('Secret')).toBeDefined()
  expect(document.activeElement).toBe(field('OTLP endpoint'))
})

it('asks for the value of a secret, and keeps the dialog after a refusal', async () => {
  await openSecretDialog()
  await fill('Value', '')
  await submit('dialog form')
  expect(text()).toContain('Enter the value.')
  expect(writes()).toEqual([])
  await fill('Value', 'Bearer something')
  refusal = { status: 409, body: { code: 'secrets.name-already-exists' } }
  await submit('dialog form')
  expect(text()).toContain('Another secret in this tenant already has this name.')
  expect(field('Name').value).toBe('fresh-secret')
})

it('forgets the value with Cancel and with Escape', async () => {
  await openSecretDialog()
  await click('Cancel')
  expect(container.querySelector('dialog')).toBeNull()
  await click('New secret')
  expect(field('Value').value).toBe('')
  await fill('Value', 'Bearer something')
  await act(async () => {
    container.querySelector('dialog')!.dispatchEvent(new Event('cancel', { cancelable: true }))
  })
  expect(container.querySelector('dialog')).toBeNull()
  await click('New secret')
  expect(field('Value').value).toBe('')
})

it('clears the value after five minutes away and says why', async () => {
  vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] })
  await openSecretDialog()
  vi.spyOn(document, 'hasFocus').mockReturnValue(false)
  await act(async () => window.dispatchEvent(new Event('blur')))
  await act(async () => vi.advanceTimersByTime(4 * 60_000))
  expect(field('Value').value).toBe('Bearer something')
  await act(async () => vi.advanceTimersByTime(61_000))
  expect(field('Value').value).toBe('')
  expect(text()).toContain('The value was cleared because you were away')
  expect(field('Name').value).toBe('fresh-secret')
  vi.mocked(document.hasFocus).mockRestore()
})

/** jsdom has no layout, so this reports hidden sections to the open dialogs as the browser does. */
const reportSections = () => {
  const reports = new Set<() => void>()
  vi.stubGlobal(
    'ResizeObserver',
    class {
      private readonly report: () => void
      constructor(report: () => void) {
        this.report = report
      }
      observe() {
        reports.add(this.report)
      }
      disconnect() {
        reports.delete(this.report)
      }
    },
  )
  Object.defineProperty(Element.prototype, 'checkVisibility', {
    configurable: true,
    value: function (this: Element) {
      return shown(this)
    },
  })
  return () => act(async () => reports.forEach((report) => report()))
}
const back = () =>
  act(async () => {
    const left = new Promise((resolve) =>
      window.addEventListener('popstate', resolve, { once: true }),
    )
    window.history.back()
    await left
  })

it('closes the dialogs of the configuration when the Back button shows another section', async () => {
  const report = reportSections()
  await open('/telemetry/main')
  await click('Configuration')
  await fill('OTLP endpoint', 'https://eu.otlp.example.net')
  await click('New secret')
  await fill('Value', 'Bearer something')
  await back()
  await report()
  expect(window.location.pathname).toBe('/telemetry/main')
  expect(container.querySelector('dialog')).toBeNull()
  await click('Configuration ●, unsaved changes')
  expect(container.querySelector('dialog')).toBeNull()
  expect(field('OTLP endpoint').value).toBe('https://eu.otlp.example.net')
  await click('New secret')
  expect(field('Value').value).toBe('')
  await click('Cancel')
  await click('Discard')
  expect(text()).toContain('Discard the changes?')
  await back()
  await report()
  expect(container.querySelector('dialog')).toBeNull()
})

describe('a secret that is being created while Back shows another section', () => {
  let answer: ReturnType<typeof deferred<void>>
  let report: () => Promise<void>
  const dialog = () => container.querySelector('dialog')
  beforeEach(async () => {
    report = reportSections()
    await open('/telemetry/main')
    await click('Configuration')
    await click('New secret')
    await fill('Name', 'fresh-secret')
    await fill('Value', 'Bearer something')
    answer = deferred<void>()
    held = answer.promise
    await submit('dialog form')
    await back()
    await report()
  })

  it('leaves no value in the page, and is selected in the draft when it exists', async () => {
    expect(dialog()!.open).toBe(false)
    expect(dialog()!.querySelector<HTMLInputElement>('input[type=password]')?.value ?? '').toBe('')
    expect(container.innerHTML).not.toContain('Bearer something')
    await act(async () => answer.resolve())
    expect(dialog()).toBeNull()
    await click('Configuration ●, unsaved changes')
    expect(text()).toContain('fresh-secret')
    expect(writes()).toHaveLength(1)
  })

  it('is shown again with the reason when the server refused it', async () => {
    refusal = { status: 409, body: { code: 'secrets.name-already-exists' } }
    await act(async () => answer.resolve())
    await click('Configuration')
    await report()
    expect(dialog()!.open).toBe(true)
    expect(dialog()!.textContent).toContain('Another secret in this tenant already has this name.')
    expect(dialog()!.textContent).toContain('because you left the form')
    expect(field('Name').value).toBe('fresh-secret')
  })
})

it('says why a secret cannot be created in the scope of the destination', async () => {
  destination = { ...destination, isolationScopeId: 'gone' }
  await open('/telemetry/main/configuration')
  await click('New secret')
  expect(text()).toContain('The isolation scope of the destination was not found')
  expect(control('Create secret')!.matches(':disabled')).toBe(true)
})

it('sends a new destination only once', async () => {
  await open('/telemetry/new')
  await fill('Name', 'eu-otlp')
  await fill('OTLP endpoint', 'https://otlp.example.net')
  const answer = deferred<void>()
  held = answer.promise
  await create()
  await create()
  expect(writes()).toHaveLength(1)
  await act(async () => answer.resolve())
})
