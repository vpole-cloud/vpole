// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { useAppServices } from '../../shell/AppContext'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { deferred, jsonResponse, strictFetch } from '../../test/http'
import { inMenu } from '../../test/inMenu'
import { observed, reread } from '../../test/observedPage'
import { accessFor } from '../../test/permissionCatalog'
import { TestAppShell } from '../../test/tenantAccess'
import { overrideTenantAccess, withTenantAccess } from '../../test/tenantAccessFetch'
import type { TenantRole } from '../../types'
import { guideModule } from '../guide/GuideModule'
import { telemetryArticle } from './article'
import { GroupTelemetry } from './GroupTelemetry'
import { GroupTelemetryForm } from './GroupTelemetryForm'
import { telemetrySection } from './pages'
import { ServiceTelemetry } from './ServiceTelemetry'
import { ServiceTelemetryForm } from './ServiceTelemetryForm'
import { telemetryModule } from './TelemetryModule'
import type {
  ResourceTelemetry,
  TelemetryDeliveryState,
  TelemetryGroupDefault,
  TelemetryReason,
  TelemetryReference,
  TelemetrySignalState,
} from './types'

const web = 'pole/web-service'
const database = 'pole/postgresql'
const sections = [
  { id: 'overview', label: 'Overview' },
  { id: 'logs', label: 'Logs' },
  { id: 'configuration', label: 'Configuration' },
  { id: telemetrySection, label: 'Telemetry' },
]

/** A page as those of the services: the form stays mounted while it holds a draft. */
const servicePage = (resourceType: string) =>
  function ServicePage({ id, section }: { id: string; section: string }) {
    const { navigation } = useAppServices()
    const [dirty, setDirty] = useState(false)
    const service = {
      resourceType,
      resourceId: id,
      resourceGroupId: 'apps',
      name: 'checkout',
      deleting: false,
    }
    const href = (to: string) => navigation.href(navigation.viewId, id, to)
    const asked = section === telemetrySection
    return (
      <>
        <a href={href('logs')}>Logs</a>
        <a href={href(telemetrySection)}>Form{dirty && ' ●'}</a>
        {section === 'overview' && <ServiceTelemetry service={service} />}
        <ServiceTelemetryForm service={service} shown={asked} onDirtyChange={setDirty} />
      </>
    )
  }
function GroupPage({ id, section }: { id: string; section: string }) {
  const { navigation } = useAppServices()
  const [dirty, setDirty] = useState(false)
  const href = (to: string) => navigation.href(navigation.viewId, id, to)
  return (
    <>
      <a href={href('logs')}>Logs</a>
      <a href={href(telemetrySection)}>Form{dirty && ' ●'}</a>
      <GroupTelemetryForm
        group={{ id, name: 'Applications' }}
        shown={section === telemetrySection}
        onDirtyChange={setDirty}
      />
      {section !== telemetrySection && <GroupTelemetry resourceGroupId={id} />}
    </>
  )
}
const place = (
  id: string,
  resourceType: string,
  component: (props: { id: string; section: string }) => React.ReactNode,
) => ({
  id,
  views: [
    {
      id,
      label: id,
      path: `/${id}`,
      navigation: inMenu,
      component: () => null,
      pages: { new: () => null, resource: { component: observed(component), sections } },
      access: 'tenant' as const,
    },
  ],
  resourceTypes: [{ id: resourceType, label: id, viewId: id }],
})
const registry = createAppRegistry([
  guideModule,
  telemetryModule,
  place('web-services', web, servicePage(web)),
  place('postgres', database, servicePage(database)),
  place('resource-groups', 'pole/resource-group', GroupPage),
  place('gitops', 'pole/gitops-source', () => null),
])

const ago = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
const all = { logs: true, metrics: true, traces: true }
const main: TelemetryReference = { visible: true, id: 'main', name: 'main-otlp' }
const payments: TelemetryReference = { visible: true, id: 'payments', name: 'payments-otlp' }
const hidden: TelemetryReference = { visible: false, id: null, name: null }
const state = (changes: Partial<TelemetrySignalState> = {}): TelemetryDeliveryState => {
  const signal = {
    state: 'Delivering' as const,
    reason: null,
    sinceUtc: ago(100),
    lastAcceptedAtUtc: ago(0),
    ...changes,
  }
  return {
    state: signal.state,
    reason: signal.reason,
    sinceUtc: signal.sinceUtc,
    checkedAtUtc: ago(0),
    logs: signal,
    metrics: signal,
    traces: signal,
  }
}
const failing = (reason: TelemetryReason | null) => state({ state: 'Failing', reason })
type Delivered = Extract<ResourceTelemetry['effective'], { kind: 'Delivered' }>
const delivered = (changes: Partial<Delivered> = {}): Delivered => ({
  kind: 'Delivered',
  destination: main,
  signals: all,
  source: 'ResourceGroup',
  delivery: state(),
  ...changes,
})
const times = { createdAtUtc: ago(1000), updatedAtUtc: ago(1000) }
const own = (destination: TelemetryReference, signals = all, revision = 4) => ({
  binding: {
    id: 'choice',
    delivery: { kind: 'Destination' as const, destination, signals },
    revision,
    gitOps: null,
    ...times,
  },
  effective: delivered({ destination, signals, source: 'Resource' }),
})
const off = {
  binding: {
    id: 'choice',
    delivery: { kind: 'OptedOut' as const },
    revision: 2,
    gitOps: null,
    ...times,
  },
  effective: { kind: 'OptedOut' as const },
}
const gitOps = {
  sourceId: 'source',
  sourceUrl: 'github.com/pole/declarations',
  blocker: null,
  pendingRemoval: false,
  configurationApplied: true,
}
const defaultOf = (changes: Partial<TelemetryGroupDefault> = {}): TelemetryGroupDefault => ({
  id: 'default',
  resourceGroupId: 'apps',
  destination: main,
  signals: all,
  delivery: state(),
  revision: 7,
  ...times,
  ...changes,
})
const part = (...names: string[]) => ({
  count: names.length,
  first: names.map((name) => ({ resourceType: web, resourceId: name, name })),
})

let root: Root
let container: HTMLDivElement
let telemetry: ResourceTelemetry
let groupDefault: TelemetryGroupDefault | null
let refusal: { status: number; body: Record<string, unknown> } | undefined
let failRead: boolean
let held: Promise<void> | undefined
const requests = strictFetch()
const versionSent = (init?: RequestInit) => new Headers(init?.headers).get('If-Match')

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
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  telemetry = {
    resourceType: web,
    resourceId: 'one',
    canSend: all,
    binding: null,
    effective: delivered(),
    droppedWithoutHeader: null,
  }
  groupDefault = defaultOf()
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
      pageNumber: 1,
      pageSize: 100,
    })
    if (method !== 'GET') {
      // The server would accept the change without a condition, and then the last writer wins.
      if (!versionSent(init)) return requests.unhandled(input, init)
      await held
      if (refusal) return jsonResponse(refusal.body, refusal.status)
      if (method === 'DELETE') return new Response(null, { status: 204 })
      if (path === '/telemetry/bindings') return jsonResponse(telemetry)
      if (path === '/telemetry/group-defaults/apps') return jsonResponse(defaultOf())
      return requests.unhandled(input, init)
    }
    if (failRead) return jsonResponse({ title: 'No answer' }, 503)
    if (path === '/telemetry/bindings') return jsonResponse(telemetry)
    if (path === '/telemetry/group-defaults/apps')
      return groupDefault
        ? jsonResponse(groupDefault)
        : jsonResponse({ code: 'telemetry.group-default-not-found' }, 404)
    if (path === '/telemetry/group-defaults/apps/services')
      return jsonResponse({
        followDefault: part('checkout', 'storefront'),
        ownDestination: part('ledger'),
        optedOut: part('reports'),
      })
    if (path === '/telemetry/destinations')
      return jsonResponse(
        paged([
          { id: 'main', name: 'main-otlp', resourceGroupId: 'apps' },
          { id: 'payments', name: 'payments-otlp', resourceGroupId: 'data' },
        ]),
      )
    if (path === '/resource-groups/apps') return jsonResponse({ id: 'apps', name: 'Applications' })
    if (path === '/resource-groups' || path === '/resource-groups/')
      return jsonResponse(
        paged([
          { id: 'apps', name: 'Applications' },
          { id: 'data', name: 'Customer data' },
        ]),
      )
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
const page = '/web-services/one'
const form = `${page}/telemetry`
const groupForm = '/resource-groups/apps/telemetry'
const content = () => container.querySelector('#app-content')!
const shown = (element: Element) => !element.closest('[hidden]')
const text = () => content().textContent ?? ''
const link = (name: string) =>
  [...content().querySelectorAll('a')].find((item) => shown(item) && item.textContent === name)
const press = (element: HTMLElement | undefined | null) =>
  act(async () => {
    if (!element) throw new Error('Missing control')
    element.click()
  })
const button = (name: string) =>
  [...content().querySelectorAll('button')].find((item) => shown(item) && item.textContent === name)
/** A radio button or checkbox by the bold name beside it. */
const option = (name: string) =>
  [...content().querySelectorAll('label')]
    .find((label) => label.querySelector('strong')?.textContent === name)
    ?.querySelector('input')
const select = () => content().querySelector('select')!
const pick = (value: string) =>
  act(async () => {
    Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value')!.set!.call(
      select(),
      value,
    )
    select().dispatchEvent(new Event('change', { bubbles: true }))
  })
const save = () =>
  act(async () => {
    content()
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    // The focus moves after the next frame.
    await new Promise((resolve) => window.setTimeout(resolve))
  })
const facts = () =>
  Object.fromEntries(
    [...content().querySelectorAll('.create-summary > div')].map((item) => [
      item.querySelector('dt')!.textContent,
      item.querySelector('dd')?.textContent ?? '',
    ]),
  )
const signals = () =>
  [...content().querySelectorAll('[aria-label="Signals"] li')].map((item) => item.textContent)
const writes = () =>
  requests.fetch.mock.calls
    .filter(([, init]) => init?.method && init.method !== 'GET')
    .map(([input, init]) => ({
      method: init!.method,
      path: String(input).replace('http://localhost/api/v1/telemetry', ''),
      version: versionSent(init),
      body: init!.body ? JSON.parse(String(init!.body)) : undefined,
    }))

it('shows where the data of a service goes and where the choice comes from', async () => {
  await open(page)
  expect(text()).toContain('DeliveringTo main-otlp, the default of Applications')
  expect(signals()).toEqual(['Logs', 'Metrics', 'Traces'])
  expect(link('main-otlp')?.getAttribute('href')).toBe('/telemetry/main')
  expect(link('Applications')?.getAttribute('href')).toBe('/resource-groups/apps')
  expect(link('Change')?.getAttribute('href')).toBe(form)
  expect(text()).toContain('It does not change the status of the services.')
})

it.each<[string, Partial<ResourceTelemetry>, RegExp]>([
  ['an own destination', own(payments), /DeliveringTo payments-otlpLogs/],
  [
    'no data yet',
    { effective: delivered({ delivery: state({ state: 'NoData', sinceUtc: null }) }) },
    /No data yet.*Applications\. The first data can take a few minutes\./,
  ],
  [
    'no answer',
    { effective: delivered({ delivery: failing('NoAnswer') }) },
    /Failing.*Applications\. The destination does not answer since [^.]+\.Logs/,
  ],
  [
    'no collector',
    { effective: delivered({ delivery: failing('CollectorUnavailable') }) },
    /The telemetry collector is not available since [^.]+\. Ask a platform administrator\./,
  ],
  [
    'a hidden destination that fails',
    { effective: delivered({ destination: hidden, delivery: failing(null) }) },
    /To a destination in a group that you cannot see, the default of Applications, since [^.]+\. Ask somebody who can open it\./,
  ],
  [
    'an old state',
    { effective: delivered({ delivery: { ...failing('NoAnswer'), checkedAtUtc: ago(45) } }) },
    /Failing at .*Applications\. vPole cannot read the collector now\.Logs/,
  ],
  ['a service that is turned off', off, /Turned offThis service does not follow the default/],
  [
    'nothing chosen',
    { effective: { kind: 'NotConfigured' } },
    /Choose a destination.*Not sentThis service has no choice of its own, and Applications has no default\./,
  ],
])('explains the state of a service: %s', async (_, changes, expected) => {
  telemetry = { ...telemetry, ...changes }
  await open(page)
  expect(text()).toMatch(expected)
})

it('names only what a database can send, and says when that is nothing', async () => {
  const canSend = { ...all, traces: false }
  telemetry = { ...telemetry, resourceType: database, canSend }
  await open('/postgres/one')
  expect(signals()).toEqual(['Logs', 'Metrics'])

  telemetry = {
    ...telemetry,
    effective: delivered({ signals: { logs: false, metrics: false, traces: true } }),
  }
  await reread()
  expect(text()).toContain(
    'Nothing to sendOnly traces are chosen for main-otlp, and PostgreSQL does not send traces.',
  )
  expect(text()).not.toContain('Delivering')
})

it('says that data came without the header, only for signals that are sent', async () => {
  const drop = (count: number, minutes: number) => ({
    count,
    sinceUtc: ago(minutes),
    lastAtUtc: ago(1),
  })
  const droppedWithoutHeader = { logs: drop(1, 20), metrics: null, traces: drop(1240, 40) }
  telemetry = { ...telemetry, droppedWithoutHeader }
  await open(page)
  expect(text()).toMatch(
    /vPole drops data of this application\. About 1,240 spans and 1 log record since .* came without the header x-vpole-deployment\./,
  )
  const more = [...container.querySelectorAll('a')].find((link) => link.textContent === 'Read more')
  expect(more?.getAttribute('href')).toBe('/guide/telemetry#the-header-of-vpole')
  // The variable is not there for everybody, so the text says where the value is then.
  expect(text()).toContain('add this one from OTEL_EXPORTER_OTLP_HEADERS.')
  expect(text()).toContain(
    'If the service has its own OTEL_EXPORTER_OTLP_ENDPOINT with the address of the collector of vPole, vPole does not set that variable.',
  )
  expect(text()).toContain('Remove your variable, and vPole sets both.')
  expect(text()).toContain('vpole.resource_deployment.id in OTEL_RESOURCE_ATTRIBUTES')
  const guide = JSON.stringify(await telemetryArticle.load())
  for (const name of [
    'x-vpole-deployment',
    'OTEL_EXPORTER_OTLP_HEADERS',
    'vpole.resource_deployment.id=',
    'OTEL_RESOURCE_ATTRIBUTES',
  ])
    expect(guide).toContain(name)
  telemetry = { ...telemetry, ...own(main, { ...all, traces: false }) }
  await reread()
  expect(text()).toContain('About 1 log record since')
  telemetry = { ...telemetry, ...off }
  await reread()
  expect(text()).not.toContain('drops data')
})

it('leaves a choice that Git manages to Git', async () => {
  const { binding, effective } = own(main)
  telemetry = { ...telemetry, effective, binding: { ...binding, gitOps } }
  await open(page)
  expect(text()).toContain('Managed by github.com/pole/declarations, change it in Git.')
  expect(link('Change')).toBeUndefined()
  await press(link('Form'))
  expect(text()).toContain('Edit this configuration in Git.')
  expect(content().querySelector('form')).toBeNull()
})

it('offers a reader no change, and shows nothing without access to the choice', async () => {
  await open(page, 'Viewer')
  expect(text()).toContain('To main-otlp')
  expect(link('Change')).toBeUndefined()
  await press(link('Form'))
  expect(text()).toContain('Your access does not allow changing this.')
})

it('asks for nothing without access to the choice', async () => {
  const access = accessFor('alpha', 'Viewer')
  overrideTenantAccess('alpha', {
    ...access,
    resourceGroups: {
      all: access.resourceGroups.all.filter((id) => id !== 'pole/telemetry.bindings.read'),
      groups: {},
    },
  })
  await open(page, 'Viewer')
  expect(text()).not.toContain('Telemetry')
  const read = requests.fetch.mock.calls.map(([input]) => String(input))
  expect(read.some((url) => url.includes('/telemetry/bindings'))).toBe(false)
})

it('keeps the last known state when a later read fails', async () => {
  await open(page)
  failRead = true
  await reread()
  expect(text()).toContain('The last known state is shown.')
  expect(text()).toContain('To main-otlp')
})

it('gives a service its own destination and returns to its page', async () => {
  await open(form)
  expect(facts()).toMatchObject({ Destination: 'main-otlp, as before', Restart: 'None' })
  expect(button('Save')?.disabled).toBe(true)
  await press(option('Own destination'))
  expect([...select().options].map((item) => item.textContent)).toEqual([
    'Select a destination',
    'main-otlp, Applications',
    'payments-otlp, Customer data',
  ])
  await save()
  expect(text()).toContain('Select a destination.')
  expect(document.activeElement).toBe(select())
  await pick('payments')
  await press(option('Traces'))
  expect(facts()).toEqual({
    Destination: 'payments-otlp instead of main-otlp',
    Signals: 'Logs and metrics, no traces',
    Restart: 'None',
  })
  await save()
  expect(writes()).toEqual([
    {
      method: 'PUT',
      path: '/bindings',
      version: '"one.0"',
      body: {
        resourceType: web,
        resourceId: 'one',
        delivery: {
          kind: 'Destination',
          destinationId: 'payments',
          signals: { ...all, traces: false },
        },
      },
    },
  ])
  expect(window.location.pathname).toBe(page)
  expect(container.textContent).toContain('checkout sends its telemetry to payments-otlp now.')
})

it('turns a service off, and lets it follow its group again', async () => {
  telemetry = { ...telemetry, ...own(payments) }
  await open(form)
  await press(option('Nowhere'))
  expect(facts()).toEqual({ Destination: 'None instead of payments-otlp', Restart: 'None' })
  await save()
  await press(link('Form'))
  await press(option('Default of the group'))
  expect(facts().Destination).toBe('main-otlp instead of payments-otlp')
  await save()
  expect(writes()).toEqual([
    {
      method: 'PUT',
      path: '/bindings',
      version: '"choice.4"',
      body: {
        resourceType: web,
        resourceId: 'one',
        delivery: { kind: 'OptedOut' },
      },
    },
    {
      method: 'DELETE',
      path: '/bindings?resourceType=pole%2Fweb-service&resourceId=one',
      version: '"choice.4"',
      body: undefined,
    },
  ])
})

it('starts with an own destination when nothing is sent, and has no draft yet', async () => {
  telemetry = { ...telemetry, effective: { kind: 'NotConfigured' } }
  groupDefault = null
  await open(form)
  expect(option('Own destination')?.checked).toBe(true)
  expect(text()).toContain('Applications has no default now, so nothing is sent.')
  expect(link('Form')).toBeDefined()
  await pick('main')
  expect(link('Form ●')).toBeDefined()
  expect(facts().Destination).toBe('main-otlp, nothing was sent before')
})

it('lets a database choose only the signals that it sends', async () => {
  const canSend = { ...all, traces: false }
  telemetry = { ...telemetry, resourceType: database, canSend, ...own(main) }
  await open('/postgres/one/telemetry')
  expect(option('Traces')).toMatchObject({ checked: false, disabled: true })
  expect(text()).toContain('PostgreSQL does not send traces')
  expect(text()).toContain('main-otlp: logs and metrics. Follows later changes of the group.')
  await press(option('Logs'))
  await press(option('Metrics'))
  await save()
  expect(text()).toContain('Select at least one.')
  expect(document.activeElement).toBe(option('Logs'))
  await press(option('Metrics'))
  await save()
  expect(writes()[0].body.delivery.signals).toEqual({ logs: false, metrics: true, traces: false })
})

it('says when the default of the group has nothing for a database', async () => {
  const canSend = { ...all, traces: false }
  telemetry = { ...telemetry, resourceType: database, canSend, ...own(main) }
  groupDefault = defaultOf({ signals: { logs: false, metrics: false, traces: true } })
  await open('/postgres/one/telemetry')
  expect(text()).toContain('main-otlp: nothing that PostgreSQL sends.')
  await press(option('Default of the group'))
  expect(facts().Signals).toBe('None')
})

it('offers only destinations that the reader may use, and counts the others', async () => {
  const access = accessFor('alpha', 'Member')
  const use = 'pole/telemetry.destinations.use'
  overrideTenantAccess('alpha', {
    ...access,
    resourceGroups: {
      all: access.resourceGroups.all.filter((id) => id !== use),
      groups: { apps: [use] },
    },
  })
  telemetry = { ...telemetry, ...own(payments) }
  await open(form)
  expect(select().value).toBe('payments')
  expect(text()).toContain('1 more is in a group where you cannot use it.')
  await press(option('Traces'))
  await save()
  expect(text()).toContain('Your access does not allow choosing this destination.')
  expect(writes()).toEqual([])
  await pick('main')
  await save()
  expect(writes()).toHaveLength(1)
})

it('does not name a hidden destination, and asks for another one', async () => {
  telemetry = { ...telemetry, ...own(hidden) }
  await open(form)
  expect(select().selectedOptions[0].textContent).toBe(
    'A destination in a group that you cannot see',
  )
  expect(facts().Destination).toBe('A destination in a group that you cannot see, as before')
  await press(option('Traces'))
  await save()
  expect(text()).toContain('Select a destination.')
  expect(writes()).toEqual([])
})

it('does not take two hidden destinations for the same one', async () => {
  telemetry = { ...telemetry, ...own(hidden) }
  groupDefault = defaultOf({ destination: hidden })
  await open(form)
  await press(option('Default of the group'))
  expect(facts().Destination).toBe(
    'A destination in a group that you cannot see, the default of Applications',
  )
  expect(button('Save')?.disabled).toBe(false)
})

it('asks before the reader leaves the page with a draft', async () => {
  await open(form)
  await press(option('Nowhere'))
  await press(container.querySelector<HTMLElement>('a[href="/postgres"]'))
  expect(document.body.textContent).toContain('Discard unsaved changes?')
  expect(window.location.pathname).toBe(form)
})

it('keeps a draft while the reader looks at another section', async () => {
  await open(form)
  await press(option('Nowhere'))
  await press(link('Logs'))
  expect(window.location.pathname).toBe(`${page}/logs`)
  await press(link('Form ●'))
  expect(option('Nowhere')?.checked).toBe(true)
  await press(button('Cancel'))
  expect(window.location.pathname).toBe(page)
  await press(link('Form'))
  expect(option('Default of the group')?.checked).toBe(true)
  expect(writes()).toEqual([])
})

it('does not take the reader back from the section they went to during the save', async () => {
  const answer = deferred<void>()
  held = answer.promise
  await open(form)
  await press(option('Nowhere'))
  await save()
  await save()
  await press(link('Logs'))
  await act(async () => answer.resolve())
  expect(writes()).toHaveLength(1)
  expect(window.location.pathname).toBe(`${page}/logs`)
  expect(link('Form')).toBeDefined()
})

it('asks which choice to keep when somebody else changed it', async () => {
  telemetry = { ...telemetry, ...own(main) }
  await open(form)
  await press(option('Nowhere'))
  telemetry = { ...telemetry, ...own(payments, all, 5) }
  await reread()
  expect(text()).toContain('Somebody else changed this choice')
  await save()
  expect(writes()).toEqual([])
  await press(button('Keep my choice'))
  await save()
  expect(writes()[0]).toMatchObject({
    version: '"choice.5"',
    body: { delivery: { kind: 'OptedOut' } },
  })

  await press(link('Form'))
  await press(option('Nowhere'))
  telemetry = { ...telemetry, ...own(main, all, 6) }
  await reread()
  await press(button('Use the saved choice'))
  expect(select().value).toBe('main')
  expect(button('Save')?.disabled).toBe(true)
})

it('keeps asking when the reader changes the draft further instead of answering', async () => {
  telemetry = { ...telemetry, ...own(main) }
  await open(form)
  await press(option('Nowhere'))
  telemetry = { ...telemetry, ...own(main, all, 5) }
  await reread()
  await press(option('Default of the group'))
  expect(text()).toContain('Somebody else changed this choice')
  await save()
  expect(writes()).toEqual([])
})

it('asks about a choice that was removed and made again with the same revision', async () => {
  telemetry = { ...telemetry, ...own(main, all, 1) }
  await open(form)
  await press(option('Nowhere'))
  const again = own(payments, all, 1)
  telemetry = {
    ...telemetry,
    ...again,
    binding: { ...again.binding, id: 'made again' },
  }
  await reread()
  expect(text()).toContain('Somebody else changed this choice')
})

it('follows the server when the reader has taken their change back', async () => {
  telemetry = { ...telemetry, ...own(main) }
  await open(form)
  await press(option('Nowhere'))
  await press(option('Own destination'))
  expect(link('Form ●')).toBeUndefined()
  telemetry = { ...telemetry, ...own(payments, all, 5) }
  await reread()
  expect(text()).not.toContain('Somebody else changed this choice')
  expect(select().value).toBe('payments')
  expect(link('Form ●')).toBeUndefined()
})

it('accepts the first click after the group got a default meanwhile', async () => {
  telemetry = { ...telemetry, effective: { kind: 'NotConfigured' } }
  groupDefault = null
  await open(form)
  await press(option('Nowhere'))
  telemetry = { ...telemetry, effective: delivered() }
  groupDefault = defaultOf()
  await reread()
  expect(option('Nowhere')?.checked).toBe(true)
  await press(option('Own destination'))
  expect(option('Own destination')?.checked).toBe(true)
  expect(link('Form ●')).toBeDefined()
})

it('does not take the own save for a change by somebody else', async () => {
  const answer = deferred<void>()
  held = answer.promise
  telemetry = { ...telemetry, ...own(main) }
  await open(form)
  await pick('payments')
  await save()
  telemetry = { ...telemetry, ...own(payments, all, 5) }
  await reread()
  expect(text()).not.toContain('Somebody else changed this choice')
  await act(async () => answer.resolve())
  expect(writes()).toHaveLength(1)
  expect(window.location.pathname).toBe(page)
})

it('keeps the choice of the group open when it is the saved one already', async () => {
  telemetry = { ...telemetry, effective: { kind: 'NotConfigured' } }
  groupDefault = null
  await open(form)
  await press(option('Default of the group'))
  await reread()
  expect(option('Default of the group')?.checked).toBe(true)
  expect(button('Save')?.disabled).toBe(true)
})

it('keeps the draft and says why the server refused it', async () => {
  refusal = { status: 409, body: { code: 'telemetry.git-owned', detail: 'Git manages this.' } }
  await open(form)
  await press(option('Nowhere'))
  await save()
  expect(content().querySelector('[role="alert"]')?.textContent).toContain('Git manages this.')
  expect(option('Nowhere')?.checked).toBe(true)
  expect(window.location.pathname).toBe(form)
})

const changedByOthers = { code: 'revision-changed', title: 'It changed after you read it' }

it('asks which choice to keep when the server refuses an old version', async () => {
  telemetry = { ...telemetry, ...own(main, all, 1) }
  await open(form)
  await press(option('Nowhere'))
  // Removed and made again: nothing but the ID tells it from the choice that the page has read.
  const again = own(payments, all, 1)
  telemetry = { ...telemetry, ...again, binding: { ...again.binding, id: 'again' } }
  refusal = { status: 412, body: changedByOthers }
  expect(text()).not.toContain('Somebody else changed this choice')
  await save()
  expect(writes().map(({ version }) => version)).toEqual(['"choice.1"'])
  expect(text()).toContain('Somebody else changed this choice')
  expect(text()).not.toContain(changedByOthers.title)
  expect(option('Nowhere')?.checked).toBe(true)

  refusal = undefined
  await press(button('Keep my choice'))
  await save()
  expect(writes().at(-1)).toMatchObject({
    version: '"again.1"',
    body: { delivery: { kind: 'OptedOut' } },
  })
  expect(window.location.pathname).toBe(page)
})

it('asks which default to keep when somebody else made the first one', async () => {
  groupDefault = null
  await open(groupForm)
  await pick('payments')
  groupDefault = defaultOf({ revision: 1 })
  refusal = { status: 412, body: changedByOthers }
  await save()
  expect(writes().map(({ version }) => version)).toEqual(['"apps.0"'])
  expect(text()).toContain('Somebody else changed this choice')
  expect(select().value).toBe('payments')
  await press(button('Use the saved choice'))
  expect(select().value).toBe('main')
  expect(writes()).toHaveLength(1)
})

it('shows the default of a group, and that it is the state of the destination', async () => {
  await open('/resource-groups/apps')
  expect(text()).toContain('DeliveringTo main-otlp')
  expect(text()).toContain('This is the state of the destination.')
  expect(link('Change default')?.getAttribute('href')).toBe(groupForm)
  groupDefault = defaultOf({ destination: hidden })
  await reread()
  expect(text()).toContain('To a destination in a group that you cannot see')
  groupDefault = null
  await reread()
  expect(text()).toContain('Not sentOnly services with their own destination send data.')
  expect(link('Choose a default')).toBeDefined()
})

it('tells a failed read of the default from a group without one', async () => {
  failRead = true
  await open('/resource-groups/apps')
  expect(content().querySelector('[role="alert"]')).not.toBeNull()
  expect(text()).not.toContain('Not sent')
})

it('says who a new default affects before it is saved', async () => {
  await open(groupForm)
  expect(facts()).toMatchObject({ '2 services follow the default': 'checkout, storefront' })
  await pick('payments')
  expect(facts()).toEqual({
    '2 services send to payments-otlp instead of main-otlp': 'checkout, storefront',
    '1 keeps its own destination': 'ledger',
    '1 stays turned off': 'reports',
    'New services': 'Also use this default',
    Restart: 'None',
  })
  await save()
  expect(writes()).toEqual([
    {
      method: 'PUT',
      path: '/group-defaults/apps',
      version: '"default.7"',
      body: { delivery: { destinationId: 'payments', signals: all } },
    },
  ])
  expect(window.location.pathname).toBe('/resource-groups/apps/configuration')
})

it('claims no effect of a default that only sends traces', async () => {
  groupDefault = null
  await open(groupForm)
  await pick('main')
  await press(option('Logs'))
  await press(option('Metrics'))
  expect(facts()).toMatchObject({
    '2 services follow the new default': 'checkout, storefront',
    'Only web services and functions send traces': '',
  })
})

it('asks which default to keep when somebody else changed it', async () => {
  await open(groupForm)
  await press(option('Nowhere'))
  groupDefault = defaultOf({ destination: payments, revision: 8 })
  await reread()
  expect(text()).toContain('Somebody else changed this choice')
  await save()
  expect(writes()).toEqual([])
  await press(button('Keep my choice'))
  await save()
  expect(writes()).toEqual([
    { method: 'DELETE', path: '/group-defaults/apps', version: '"default.8"', body: undefined },
  ])
})

it('returns to the configuration of the group without a write on Cancel', async () => {
  await open(groupForm)
  await press(option('Nowhere'))
  await press(button('Cancel'))
  expect(window.location.pathname).toBe('/resource-groups/apps/configuration')
  expect(document.body.textContent).not.toContain('Discard unsaved changes?')
  expect(writes()).toEqual([])
  await press(link('Change default'))
  expect(option('A destination')?.checked).toBe(true)
  expect(select().value).toBe('main')
})

it('removes the default of a group', async () => {
  await open(groupForm)
  await press(option('Nowhere'))
  expect(facts()).toMatchObject({
    '2 services stop sending data': 'checkout, storefront',
    'New services': 'Send nothing at first',
  })
  await save()
  expect(writes()).toEqual([
    { method: 'DELETE', path: '/group-defaults/apps', version: '"default.7"', body: undefined },
  ])
})

it('gives a group its first default', async () => {
  groupDefault = null
  await open(groupForm)
  expect(option('A destination')?.checked).toBe(true)
  await pick('main')
  expect(Object.keys(facts())[0]).toBe('2 services start to send data')
  await save()
  expect(writes()[0]).toMatchObject({
    version: '"apps.0"',
    body: { delivery: { destinationId: 'main', signals: all } },
  })
})

it('starts with the destination that a link asks for, and saves it only on demand', async () => {
  groupDefault = null
  await open(`${groupForm}?destination=payments`)
  expect(select().value).toBe('payments')
  expect(facts()).not.toHaveProperty('Default now')
  expect(writes()).toEqual([])
  await save()
  expect(writes()).toEqual([
    {
      method: 'PUT',
      path: '/group-defaults/apps',
      version: '"apps.0"',
      body: { delivery: { destinationId: 'payments', signals: all } },
    },
  ])
})

it('says what the default is now when a link asks for another destination', async () => {
  groupDefault = defaultOf({ signals: { ...all, traces: false } })
  await open(`${groupForm}?destination=payments`)
  expect(select().value).toBe('payments')
  expect(option('Traces')?.checked).toBe(false)
  expect(facts()['Default now']).toBe('main-otlp')
  groupDefault = defaultOf({ destination: hidden, revision: 8 })
  await reread()
  expect(select().value).toBe('payments')
  expect(facts()['Default now']).toBe('a destination in a group that you cannot see')
})

it.each(['unknown', 'payments'])(
  'does not name a destination of a link that the reader may not use: %s',
  async (id) => {
    const access = accessFor('alpha', 'Member')
    const use = 'pole/telemetry.destinations.use'
    overrideTenantAccess('alpha', {
      ...access,
      resourceGroups: {
        all: access.resourceGroups.all.filter((item) => item !== use),
        groups: { apps: [use] },
      },
    })
    await open(`${groupForm}?destination=${id}`)
    expect(select().value).toBe('main')
    expect(facts()).not.toHaveProperty('Default now')
    expect(content().innerHTML).not.toContain(id)
  },
)

it('forgets the destination of a link when the reader takes the saved default', async () => {
  await open(`${groupForm}?destination=payments`)
  await press(option('Traces'))
  groupDefault = defaultOf({ revision: 8, signals: { ...all, logs: false } })
  await reread()
  expect(text()).toContain('Somebody else changed this choice')
  await press(button('Use the saved choice'))
  expect(select().value).toBe('main')
  expect(facts()).not.toHaveProperty('Default now')
})

it('tells the result of a save without an edit to a reader who went to another section', async () => {
  const answer = deferred<void>()
  held = answer.promise
  await open(`${groupForm}?destination=payments`)
  await save()
  await press(link('Logs'))
  groupDefault = defaultOf({ destination: payments, revision: 8 })
  // The page can see the own save before its answer.
  await reread()
  await act(async () => answer.resolve())
  expect(container.textContent).toContain('send their telemetry to payments-otlp by default now.')
  expect(window.location.pathname).toBe('/resource-groups/apps/logs')
  expect(link('Form')).toBeDefined()
  expect(writes()).toHaveLength(1)
})

it('keeps a choice without an edit that the server refused, for a reader who comes back', async () => {
  const answer = deferred<void>()
  held = answer.promise
  refusal = { status: 409, body: { code: 'telemetry.git-owned', detail: 'Git manages this.' } }
  await open(`${groupForm}?destination=payments`)
  await save()
  await press(link('Logs'))
  await act(async () => answer.resolve())
  await press(link('Form ●'))
  expect(content().querySelector('[role="alert"]')?.textContent).toContain('Git manages this.')
  expect(select().value).toBe('payments')
})

it('asks which default to keep when a choice without an edit met another one', async () => {
  await open(`${groupForm}?destination=payments`)
  groupDefault = defaultOf({ revision: 8, signals: { ...all, logs: false } })
  refusal = { status: 412, body: changedByOthers }
  await save()
  expect(text()).toContain('Somebody else changed this choice')
  refusal = undefined
  await press(button('Keep my choice'))
  expect(select().value).toBe('payments')
  await save()
  expect(writes().map(({ version }) => version)).toEqual(['"default.7"', '"default.8"'])
  // Also the signals are those that the reader sent, not those of the other choice.
  const delivery = { destinationId: 'payments', signals: all }
  expect(writes().map(({ body }) => body)).toEqual([{ delivery }, { delivery }])
})
