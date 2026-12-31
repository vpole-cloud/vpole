// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../../test/inMenu'
import { strictFetch } from '../../test/http'
import { act, useLayoutEffect, type ComponentType } from 'react'
import { useQuerySession, type QuerySession } from '../../data/querySession'
import { createRoot, type Root } from 'react-dom/client'
import { requiredLabels } from '../../test/requiredLabels'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import type { ResourcePlacement, SecretMetadata } from '../../types'
import { secretModule } from './SecretModule'
import { NewSecretPage } from './NewSecretPage'
import { secretSections } from './pages'
import { SecretListPage } from './SecretListPage'
import { SecretPage } from './SecretPage'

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
    ...secretModule,
    views: secretModule.views.map((view) => ({
      ...view,
      component: observed(SecretListPage),
      pages: {
        new: observed(NewSecretPage),
        resource: { component: observed(SecretPage), sections: secretSections },
      },
    })),
  },
  {
    id: 'custom',
    views: [
      {
        id: 'custom',
        label: 'Custom resource',
        path: '/custom',
        navigation: inMenu,
        component: () => null,
        access: 'tenant',
      },
    ],
    resourceTypes: [{ id: 'test/stateful', label: 'Custom resource', viewId: 'custom' }],
  },
])
const initial: SecretMetadata = {
  id: 'secret',
  tenantId: 'alpha',
  resourceGroupId: 'group',
  isolationScopeId: 'scope',
  name: 'application-keys',
  purpose: 'Connection credentials',
  keyNames: ['password'],
  currentVersion: 1,
  revision: 1,
  lifecycle: 'Active',
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z',
}
const placement = {
  deploymentId: 'deployment',
  isolationScopeId: 'scope',
  status: 'Applied',
  desiredOperation: 'Apply',
} as ResourcePlacement
let root: Root
let container: HTMLDivElement
let secret: SecretMetadata
let conflict: boolean
let managed: boolean
let sharingPolicy: 'Shareable' | 'OwnerOnly'
let bindingUsage: 'Runtime' | 'Bootstrap'
let placements: ResourcePlacement[]
let affected: string[]
let failureCode: string
let refusal: { status: number; code: string } | undefined
let focused: boolean
let hidden: boolean
const requests = strictFetch()
const fetchMock = requests.fetch
const json = (value: unknown) => Promise.resolve(new Response(JSON.stringify(value)))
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
  window.history.replaceState({}, '', '/secrets')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  secret = structuredClone(initial)
  conflict = false
  managed = false
  sharingPolicy = 'Shareable'
  bindingUsage = 'Runtime'
  placements = [placement]
  affected = ['deployment', 'failed']
  failureCode = 'ProjectionUnavailable'
  refusal = undefined
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    if (url.pathname.endsWith('/secrets/'))
      return init?.method === 'POST'
        ? json({ id: secret.id, revision: 1 })
        : json({
            items: [secret],
            nextCursor: url.searchParams.has('after') ? null : 'next-cursor',
          })
    if (url.pathname.endsWith('/secrets/application-keys') && init?.method === 'DELETE')
      return Promise.resolve(
        refusal
          ? new Response(JSON.stringify({ code: refusal.code }), { status: refusal.status })
          : new Response(null, { status: 204 }),
      )
    if (url.pathname.endsWith('/secrets/secret'))
      return json(
        managed
          ? {
              ...secret,
              managedBy: {
                resourceType: 'test/stateful',
                resourceId: 'consumer',
                bindingId: 'owner',
                purpose: 'credentials',
                sharingPolicy,
              },
            }
          : secret,
      )
    if (url.pathname.endsWith('/secrets/application-keys/values')) {
      if (conflict) {
        secret = { ...secret, currentVersion: 2, revision: 2 }
        return Promise.resolve(
          new Response(
            JSON.stringify({ code: 'secrets.version-changed', detail: 'private-canary' }),
            { status: 412 },
          ),
        )
      }
      secret = {
        ...secret,
        currentVersion: secret.currentVersion + 1,
        revision: secret.revision + 1,
      }
      return json({ id: secret.id, revision: secret.revision })
    }
    if (url.pathname.endsWith('/usage'))
      return json([
        {
          binding: {
            id: managed ? 'owner' : 'binding',
            name: managed ? 'owner' : 'consumer-keys',
            consumerType: 'test/stateful',
            usage: bindingUsage,
            consumerId: 'consumer',
            keyMappings: {},
          },
          affectedDeploymentIds: affected,
        },
      ])
    if (url.pathname.endsWith('/projections'))
      return json([
        {
          resourceDeploymentId: 'deployment',
          bindingId: 'binding',
          desiredVersion: secret.currentVersion,
          appliedVersion: secret.currentVersion,
          health: 'Ready',
          lastAttemptAtUtc: null,
          failureCode: null,
        },
        {
          resourceDeploymentId: 'failed',
          bindingId: 'binding',
          desiredVersion: secret.currentVersion,
          appliedVersion: 1,
          health: 'Failed',
          lastAttemptAtUtc: null,
          failureCode,
        },
      ])
    if (url.pathname.endsWith('/resource-groups'))
      return json({
        items: [{ id: 'group', name: 'Applications', tags: [], resourceCount: 1 }],
        totalCount: 1,
      })
    if (url.pathname.endsWith('/resource-groups/group'))
      return json({ id: 'group', name: 'Applications' })
    if (url.pathname.endsWith('/resources'))
      return json({
        items: [
          {
            registrationId: 'registration',
            resourceId: 'new-consumer',
            resourceTypeId: 'pole/web-service',
            displayName: 'checkout',
          },
          {
            registrationId: 'unsupported',
            resourceId: 'cache',
            resourceTypeId: 'pole/redis',
            displayName: 'cache',
          },
        ],
        totalCount: 1,
      })
    if (url.pathname.endsWith('/resource-deployments/')) return json(placements)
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
    if (url.pathname.endsWith('/bindings'))
      return refusal
        ? Promise.resolve(
            new Response(JSON.stringify({ code: refusal.code }), { status: refusal.status }),
          )
        : json({ id: 'secret', revision: 2 })
    // Whoever acted in the activity is named after the members of the tenant.
    if (url.pathname.endsWith('/members')) return json([])
    if (url.pathname.endsWith('/audit-records/resource'))
      return json({
        items: [
          {
            id: 'audit-1',
            actionId: 'pole/secret.rotated',
            occurredAtUtc: '2026-01-01T00:00:00Z',
            actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
            subjects: [
              {
                type: 'pole/secret',
                id: url.searchParams.get('resourceId'),
                name: 'api',
                resourceGroupId: 'group',
              },
            ],
            changes: [
              { field: 'version', values: { before: '1', after: '2' } },
              { field: 'keyNames', values: null },
            ],
            visibility: 'ResourceReaders',
          },
        ],
        nextCursor: null,
        retentionDays: 365,
      })
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(fetchMock))
  // The clock and the repeated checks only; requests and renders keep their real timers.
  vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] })
  vi.spyOn(document, 'hasFocus').mockImplementation(() => focused)
  vi.spyOn(document, 'hidden', 'get').mockImplementation(() => hidden)
  focused = true
  hidden = false
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
  vi.useRealTimers()
  vi.restoreAllMocks()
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
          activeTenantId: tenantId,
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
  [...container.querySelectorAll('#app-content *, dialog[open] *, .ui-notification *')]
    .filter(visible)
    .map((item) => item.textContent)
    .join(' ')
async function click(name: string) {
  await act(async () => {
    const scope = container.querySelector('dialog[open]') ?? container
    const element = [...scope.querySelectorAll<HTMLElement>('button,a')].find(
      (item) =>
        visible(item) &&
        (item.textContent === name ||
          item.getAttribute('title') === name ||
          item.getAttribute('aria-label') === name),
    )
    if (!element) throw new Error(`Missing button ${name}`)
    element.click()
  })
}
function field(name: string) {
  return [...container.querySelectorAll('label')]
    .find((label) => visible(label) && label.querySelector('.field__label')?.textContent === name)!
    .querySelector<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>(
      'input,select,textarea',
    )!
}
async function fill(name: string, value: string) {
  await act(async () => {
    const input = field(name)
    const { prototype } = [HTMLSelectElement, HTMLTextAreaElement, HTMLInputElement].find(
      (type) => input instanceof type,
    )!
    Object.getOwnPropertyDescriptor(prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(
      new Event(input instanceof HTMLSelectElement ? 'change' : 'input', { bubbles: true }),
    )
  })
}
async function submit() {
  await act(async () =>
    container
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
}
const minutes = 60_000
/** Another window gets the focus; `hide` also covers or switches the tab. */
async function leaveWindow(hide = false) {
  await act(async () => {
    focused = false
    window.dispatchEvent(new Event('blur'))
    if (!hide) return
    hidden = true
    document.dispatchEvent(new Event('visibilitychange'))
  })
}
async function showTab() {
  await act(async () => {
    hidden = false
    document.dispatchEvent(new Event('visibilitychange'))
  })
}
async function returnToWindow() {
  if (hidden) await showTab()
  await act(async () => {
    focused = true
    window.dispatchEvent(new Event('focus'))
  })
}
/** Time passes and the timers of the page run, all at once: the asynchronous clock takes seconds. */
const wait = (time: number) => act(async () => void vi.advanceTimersByTime(time))
/** Time passes without any timer, as in a sleeping computer. */
const sleep = (time: number) => vi.setSystemTime(Date.now() + time)
const awayNotice = 'The values were cleared because you were away from this window for 5 minutes.'
const writes = () =>
  fetchMock.mock.calls.filter(([, init]) => ['POST', 'PUT'].includes(init?.method ?? ''))
async function open(section = 'Overview') {
  await render()
  await click('application-keys')
  await click(section)
}

it('creates write-only values, persists only navigation and clears a hidden form', async () => {
  await render()
  await click('New secret')
  const required = ['Name', 'Resource group', 'Key 1', 'Value 1']
  expect(requiredLabels(container)).toEqual(required)
  await act(async () =>
    [...container.querySelectorAll('summary')]
      .find((item) => item.textContent === 'More settings')!
      .click(),
  )
  expect(requiredLabels(container)).toEqual([...required, 'Isolation scope'])
  await fill('Name', 'New key')
  await fill('Key 1', 'password')
  await fill('Value 1', 'private-canary')
  await submit()
  expect(text()).toContain('Name: Up to 30 lowercase letters, digits or hyphens.')
  expect(writes()).toHaveLength(0)
  await fill('Name', 'new-key')
  expect(field('Value 1').type).toBe('password')
  expect(JSON.stringify(localStorage)).not.toContain('private-canary')
  expect(window.location.search).not.toContain('private-canary')
  await leaveWindow()
  await wait(5 * minutes)
  expect(field('Value 1').value).toBe('')
  expect(field('Key 1').value).toBe('password')
  expect(text()).toContain(awayNotice)
  await returnToWindow()
  await submit()
  expect(text()).toContain('Enter every value')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  await fill('Value 1', 'private-canary')
  await submit()
  expect(
    JSON.parse(
      fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')![1]!.body as string,
    ),
  ).toEqual({
    name: 'new-key',
    purpose: '',
    resourceGroup: 'Applications',
    isolationScope: 'Production',
    values: { password: 'private-canary' },
  })
  expect(container.querySelector('input[type=password]')).toBeNull()
})

it('says that the group of a new secret is gone and keeps the entries', async () => {
  await render()
  await click('New secret')
  await fill('Name', 'new-key')
  await fill('Key 1', 'password')
  await fill('Value 1', 'private-canary')
  const baseline = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) =>
    init?.method === 'POST'
      ? Promise.resolve(
          new Response(JSON.stringify({ code: 'resource-groups.not-found' }), { status: 404 }),
        )
      : baseline(input, init),
  )
  await submit()
  expect(text()).toContain('The selected group is no longer available. Select another one.')
  expect(field('Value 1').value).toBe('private-canary')
})

it('requires explicit current-version review after a conflict and clears values on section changes', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await submit()
  conflict = true
  await click('Replace values')
  expect(text()).not.toContain('private-canary')
  expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')).toHaveLength(1)
  expect(container.querySelector<HTMLButtonElement>('button[type=submit]')!.disabled).toBe(true)
  await click('Load the current version')
  expect(text()).toContain('This is version 2 now')
  conflict = false
  await submit()
  await click('Replace values')
  const last = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)!
  expect(new Headers(last[1]!.headers).get('If-Match')).toBe('"secret.2"')
  expect(field('Value 1').value).toBe('')
  await fill('Value 1', 'discard-me')
  await click('Overview')
  await click('Values')
  expect(field('Value 1').value).toBe('')
})

it.each(['before', 'after'])(
  'keeps the entries when only a user of the secret was added %s the values are sent',
  async (moment) => {
    await open('Values')
    await fill('Value 1', 'private-canary')
    const added = () => {
      secret = { ...secret, revision: 2 }
    }
    if (moment === 'before') {
      added()
      await act(async () => querySession.client.refetchQueries())
    } else {
      const baseline = fetchMock.getMockImplementation()!
      fetchMock.mockImplementation((input, init) => {
        if (!String(input).endsWith('/values') || secret.revision === 2)
          return baseline(input, init)
        added()
        return Promise.resolve(
          new Response(JSON.stringify({ code: 'secrets.version-changed' }), { status: 412 }),
        )
      })
      await submit()
      await click('Replace values')
    }
    expect(text()).toContain('The stored values are the same, and your entries are still here.')
    expect(text()).not.toContain('Load the current version')
    expect(field('Value 1').value).toBe('private-canary')
    await submit()
    await click('Replace values')
    const last = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)!
    expect(new Headers(last[1]!.headers).get('If-Match')).toBe('"secret.2"')
    expect(text()).toContain('Version 2 was saved.')
    expect(text()).not.toContain('The stored values are the same')
  },
)

it('never calls the stored values the same after somebody else replaced them', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  secret = { ...secret, revision: 2 }
  await act(async () => querySession.client.refetchQueries())
  expect(text()).toContain('The stored values are the same')
  secret = { ...secret, revision: 3, currentVersion: 2 }
  await act(async () => querySession.client.refetchQueries())
  expect(text()).toContain('The secret was changed after you opened this form.')
  expect(text()).not.toContain('The stored values are the same')
  await click('Load the current version')
  expect(text()).toContain('This is version 2 now')
  expect(text()).not.toContain('The stored values are the same')
  expect(field('Value 1').value).toBe('private-canary')
})

it('shows secret activity with the version change and key names by name only', async () => {
  await open('Activity')
  const request = fetchMock.mock.calls
    .map(([url]) => new URL(String(url), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/audit-records/resource'))
    .at(-1)
  expect(request?.searchParams.get('resourceType')).toBe('pole/secret')
  expect(request?.searchParams.get('resourceId')).toBe('secret')
  expect(text()).toContain('ada replaced the values of the secret')
  expect(window.location.pathname).toBe('/secrets/secret/activity')
})

it('labels bootstrap grants without promising runtime projections', async () => {
  bindingUsage = 'Bootstrap'
  await open('Used by')
  const row = container.querySelector('[data-testid=secret-user-binding]')!
  expect(row.textContent).toContain('Read once, when the resource is created')
  expect(row.textContent).not.toContain('Deliver')
})

it('keeps managed owner bindings protected and viewer actions unavailable', async () => {
  managed = true
  await open('Values')
  expect(text()).toContain('Change its values there')
  await click('Used by')
  expect(text()).toContain('Owner of this secret')
  expect(text()).not.toContain('Remove access')
  await render('Viewer')
  expect(text()).not.toContain('Add resource')
  await click('Values')
  expect(container.querySelector('input[type=password]')).toBeNull()
})

it('keeps owner-only credentials private while allowing ordinary managed secrets to be shared', async () => {
  managed = true
  sharingPolicy = 'OwnerOnly'
  await open('Overview')
  expect(text()).toContain('Only its owner can use it.')
  expect(text()).not.toContain('Other resources can use it too.')
  await click('Used by')
  expect(text()).toContain('Owner of this secret')
  expect(text()).not.toContain('Add resource')
  expect(text()).not.toContain('Remove access')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
})

it('allows new sharing bindings for shareable managed credentials', async () => {
  managed = true
  await open('Used by')
  expect(text()).toContain('Add resource')
  await click('Add resource')
  await fill('Resource', 'registration')
  await click('Give access')
  expect(
    fetchMock.mock.calls.some(
      ([url, init]) => String(url).endsWith('/bindings') && init?.method === 'POST',
    ),
  ).toBe(true)
})

it('offers resources that can use a secret and rejects deployments spanning isolation scopes', async () => {
  await open('Used by')
  await click('Add resource')
  await fill('Resource', 'registration')
  expect(field('Resource').textContent).toContain('checkout')
  expect(field('Resource').textContent).not.toContain('cache')
  expect(text()).toContain('The access is called checkout-application-keys.')
  await click('Give access')
  const post = fetchMock.mock.calls.find(
    ([url, init]) => String(url).endsWith('/bindings') && init?.method === 'POST',
  )!
  expect(String(post[0])).toContain('/secrets/application-keys/bindings')
  expect(JSON.parse(post[1]!.body as string)).toEqual({
    name: 'checkout-application-keys',
    consumer: { kind: 'WebService', name: 'checkout' },
    keyMappings: {},
  })
  await click('Add resource')
  placements = [placement, { ...placement, deploymentId: 'foreign', isolationScopeId: 'other' }]
  await fill('Resource', 'registration')
  expect(text()).toContain('it runs in another isolation scope')
  expect(
    [...container.querySelectorAll<HTMLButtonElement>('button')].find(
      (button) => button.textContent === 'Give access',
    )!.disabled,
  ).toBe(true)
})

it('preserves a successful delivery beside a failed one and does not promise that the workload read it', async () => {
  await open('Used by')
  expect(text()).toContain('Delivery failed')
  expect(text()).toContain('ProjectionUnavailable')
  expect(text()).toContain('1 of 2 deployments has version 1')
  expect(text()).toContain('other resources may need a restart')
})

it('asks for another name of the access at its field when the name is taken', async () => {
  refusal = { status: 409, code: 'secrets.binding-name-taken' }
  await open('Used by')
  await click('Add resource')
  await fill('Resource', 'registration')
  await click('Give access')
  expect(field('Name of the access').getAttribute('aria-invalid')).toBe('true')
  expect(text()).toContain('Another access has this name.')
  await fill('Name of the access', 'Not valid')
  await click('Give access')
  expect(text()).toContain('Correct the name of the access.')
  refusal = undefined
  await fill('Name of the access', 'payments')
  await click('Give access')
  const posts = fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/bindings'))
  expect(posts.map(([, init]) => JSON.parse(init!.body as string).name)).toEqual([
    'checkout-application-keys',
    'payments',
  ])
})

it('removes an access by its name and only from the version that was read', async () => {
  withResources([{ resourceId: 'consumer', displayName: 'checkout' }])
  await open('Used by')
  expect(text()).toContain('Access consumer-keys')
  const baseline = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) =>
    init?.method === 'DELETE'
      ? Promise.resolve(new Response(null, { status: 204 }))
      : baseline(input, init),
  )
  await click('Remove access of checkout')
  await act(async () =>
    [...container.querySelectorAll<HTMLButtonElement>('dialog button')]
      .find((button) => button.textContent === 'Remove access')!
      .click(),
  )
  const [url, init] = fetchMock.mock.calls.find(([, init]) => init?.method === 'DELETE')!
  expect(String(url)).toContain('/secrets/application-keys/bindings/consumer-keys')
  expect(new Headers(init!.headers).get('If-Match')).toBe('"secret.1"')
})

it('supports a source-key alias without configuring the workload', async () => {
  await open('Used by')
  await click('Add resource')
  await fill('Resource', 'registration')
  await fill('Keys', 'mapped')
  await fill('Name of password in the resource', 'APP_PASSWORD')
  await click('Give access')
  const post = fetchMock.mock.calls.find(
    ([url, init]) => String(url).endsWith('/bindings') && init?.method === 'POST',
  )!
  expect(JSON.parse(post[1]!.body as string)).toMatchObject({
    keyMappings: { password: 'APP_PASSWORD' },
  })
  expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')).toHaveLength(0)
})

it('follows cursor pagination without manufacturing a total count', async () => {
  await render()
  await click('Next page')
  expect(fetchMock.mock.calls.some(([url]) => String(url).includes('after=next-cursor'))).toBe(true)
  expect(text()).toContain('Page 2')
  await click('Previous page')
  expect(text()).toContain('Page 1')
})

it('drops a write-only draft after tenant or role changes', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await render('Viewer')
  expect(container.querySelector('input[type=password]')).toBeNull()
  await render('Owner', 'beta')
  expect(container.querySelector<HTMLInputElement>('input[type=password]')?.value ?? '').toBe('')
  expect(JSON.stringify(localStorage)).not.toContain('private-canary')
})

it('keeps token rotation outside metadata identity and never caches submitted values', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  const initialKeys = querySession.client
    .getQueryCache()
    .getAll()
    .map((query) => query.queryKey)
  await render('Owner', 'alpha', 'refreshed-token')
  expect(field('Value 1').value).toBe('private-canary')
  expect(
    querySession.client
      .getQueryCache()
      .getAll()
      .map((query) => query.queryKey),
  ).toEqual(initialKeys)
  await submit()
  await click('Replace values')
  const post = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)!
  expect(new Headers(post[1]?.headers).get('Authorization')).toBe('Bearer refreshed-token')
  expect(
    JSON.stringify(
      querySession.client
        .getQueryCache()
        .getAll()
        .map((query) => query.state),
    ),
  ).not.toContain('private-canary')
  expect(querySession.client.getMutationCache().getAll()).toHaveLength(0)
})

it('does not resume a completed rotation after leaving its permission scope', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await submit()
  let complete!: (value: Response) => void
  const response = new Promise<Response>((resolve) => {
    complete = resolve
  })
  const original = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) =>
    String(input).endsWith('/values') ? response : original(input, init),
  )
  await click('Replace values')
  await render('Viewer')
  const count = fetchMock.mock.calls.length
  await act(async () => {
    complete(new Response(JSON.stringify({ id: 'secret', revision: 2 })))
  })
  expect(fetchMock.mock.calls).toHaveLength(count)
  expect(container.querySelector('input[type=password]')).toBeNull()
  expect(text()).not.toContain('was saved')
})

it('offers groups from later choice pages and submits their selected isolation scope', async () => {
  const baseline = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    if (url.pathname.endsWith('/resource-groups'))
      return json({
        items: [
          {
            id: url.searchParams.get('pageNumber') === '2' ? 'group2' : 'group',
            name: url.searchParams.get('pageNumber') === '2' ? 'Secondary' : 'Applications',
            tags: [],
            resourceCount: 0,
          },
        ],
        totalCount: 2,
        pageNumber: Number(url.searchParams.get('pageNumber') ?? 1),
        pageSize: 1,
      })
    if (url.pathname.endsWith('/resource-groups/group2/isolation-scopes'))
      return json([
        {
          id: 'scope2',
          resourceGroupId: 'group2',
          name: 'Secondary default',
          isDefault: true,
          lifecycle: 'active',
        },
      ])
    return baseline(input, init)
  })
  await render()
  await click('New secret')
  expect(field('Resource group').textContent).toContain('Secondary')
  await fill('Resource group', 'group2')
  await fill('Name', 'secondary-key')
  await fill('Key 1', 'password')
  await fill('Value 1', 'private-canary')
  await submit()
  const write = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')!
  expect(JSON.parse(String(write[1]?.body))).toMatchObject({
    resourceGroup: 'Secondary',
    isolationScope: 'Secondary default',
  })
})

it('allows first values for Git-owned metadata while keeping deletion unavailable', async () => {
  secret = {
    ...secret,
    currentVersion: 0,
    missingValueKeys: ['password'],
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://github.com/lsbV/example',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  }
  await open('Values')
  expect(text()).toContain('Git manages this configuration')
  expect(text()).toContain('Values are missing: password')
  expect(text()).not.toContain('More actions')
  expect(text()).not.toContain('Add key')
  expect(text()).not.toContain('Remove')
  await fill('password', 'synthetic-first-value')
  await submit()
  await click('Replace values')
  const write = fetchMock.mock.calls.find(
    ([url, init]) => String(url).endsWith('/values') && init?.method === 'PUT',
  )!
  expect(new Headers(write[1]!.headers).get('If-Match')).toBe('"secret.1"')
  expect(field('password').value).toBe('')
})

const openPage = async (path: string) => {
  window.history.replaceState({}, '', path)
  await render()
}
const button = (name: string) =>
  [...container.querySelectorAll<HTMLButtonElement>('button')].find(
    (item) => item.textContent === name,
  )!
const withResources = (items: { resourceId: string; displayName: string }[]) => {
  const baseline = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) =>
    new URL(String(input), 'http://localhost').pathname.endsWith('/resources')
      ? json({
          items: items.map((item) => ({
            ...item,
            registrationId: item.resourceId,
            resourceTypeId: 'test/stateful',
          })),
          totalCount: items.length,
        })
      : baseline(input, init),
  )
}

it('tells that a resource exists without the ID of one the reader cannot see', async () => {
  await openPage('/secrets/secret/used-by')
  expect(text()).toContain('You cannot see it, or it was just deleted.')
  expect(text()).toContain('Access consumer-keys')
  await click('More actions')
  await click('Delete secret')
  expect(text()).toContain('1 resource that you cannot see uses this secret.')
  expect(container.innerHTML.replaceAll('consumer-keys', '')).not.toContain('consumer')
  expect(button('Delete secret').disabled).toBe(true)
})

it('names the resources that keep a secret from being deleted', async () => {
  withResources([{ resourceId: 'consumer', displayName: 'checkout' }])
  await openPage('/secrets/secret')
  await click('More actions')
  await click('Delete secret')
  expect(text()).toContain('checkout uses this secret. Remove its access first.')
})

it('shows the refusal of the API in the deletion dialog and leaves after a deletion', async () => {
  const baseline = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) =>
    String(input).endsWith('/usage') || String(input).endsWith('/projections')
      ? json([])
      : baseline(input, init),
  )
  refusal = { status: 409, code: 'secrets.bindings-remain' }
  await openPage('/secrets/secret')
  expect(text()).toContain('Not used')
  await click('More actions')
  await click('Delete secret')
  await click('Delete secret')
  expect(container.querySelector('dialog[open]')!.textContent).toContain(
    'A resource still uses this secret.',
  )
  expect(window.location.pathname).toBe('/secrets/secret')
  refusal = undefined
  await click('Delete secret')
  expect(window.location.pathname).toBe('/secrets')
})

it('opens the section of its address, and the first one without a section', async () => {
  await openPage('/secrets/secret/used-by')
  expect(container.querySelector('[aria-current=page][href$="/used-by"]')).not.toBeNull()
  await act(async () => root.unmount())
  root = createRoot(container)
  await openPage('/secrets/secret')
  expect(container.querySelector('[aria-label="Recent changes"]')).not.toBeNull()
})

it('keeps the confirmation while away and does not reopen it after the values were cleared', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await submit()
  expect(container.querySelector('dialog[open]')).not.toBeNull()
  await leaveWindow()
  await wait(4 * minutes)
  expect(container.querySelector('dialog[open]')).not.toBeNull()
  await wait(minutes)
  expect(container.querySelector('dialog[open]')).toBeNull()
  expect(text()).toContain(awayNotice)
  await returnToWindow()
  await fill('Value 1', 'p')
  expect(container.querySelector('dialog[open]')).toBeNull()
})

it('treats keys that Git changed as a conflict and keeps the values of the remaining keys', async () => {
  const gitOps = {
    sourceId: 'source',
    sourceUrl: 'https://example.com/repository',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  secret = { ...secret, keyNames: ['password'], gitOps }
  await open('Values')
  await fill('password', 'private-canary')
  secret = { ...secret, keyNames: ['password', 'user'], missingValueKeys: ['user'], revision: 2 }
  await act(async () => querySession.client.refetchQueries())
  expect(text()).toContain('The secret was changed after you opened this form.')
  expect(button('Supply values').disabled).toBe(true)
  await click('Load the current version')
  expect(field('password').value).toBe('private-canary')
  expect(field('user').value).toBe('')
  expect(button('Supply values').disabled).toBe(false)
})

it('does not call its own accepted replacement a change by somebody else', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await submit()
  const baseline = fetchMock.getMockImplementation()!
  let answer!: (response: Response) => void
  const reread = new Promise<Response>((resolve) => {
    answer = resolve
  })
  fetchMock.mockImplementation((input, init) =>
    String(input).endsWith('/secrets/secret') ? reread : baseline(input, init),
  )
  await click('Replace values')
  expect(text()).not.toContain('The secret was changed after you opened this form.')
  await act(async () => answer(new Response(JSON.stringify(secret))))
  expect(text()).toContain('Version 2 was saved.')
  expect(text()).not.toContain('The secret was changed after you opened this form.')
})

it.each(['another window for 5 minutes', 'another section'])(
  'does not bring values back when the current version arrives after opening %s',
  async (left) => {
    secret = {
      ...secret,
      gitOps: {
        sourceId: 'source',
        sourceUrl: 'https://example.com/repository',
        blocker: null,
        pendingRemoval: false,
        configurationApplied: true,
      },
    }
    await open('Values')
    await fill('password', 'private-canary')
    secret = { ...secret, currentVersion: 2, revision: 2 }
    await act(async () => querySession.client.refetchQueries())
    const baseline = fetchMock.getMockImplementation()!
    let answer!: (response: Response) => void
    const reread = new Promise<Response>((resolve) => {
      answer = resolve
    })
    fetchMock.mockImplementation((input, init) =>
      String(input).endsWith('/secrets/secret') ? reread : baseline(input, init),
    )
    await click('Load the current version')
    if (left === 'another section') await click('Overview')
    else {
      await leaveWindow()
      await wait(5 * minutes)
    }
    await act(async () => answer(new Response(JSON.stringify(secret))))
    const inputs = [...container.querySelectorAll<HTMLInputElement>('input[type=password]')]
    expect(inputs.map((input) => input.value)).toEqual([''])
  },
)

it('keeps values that are copied one after the other from another window', async () => {
  secret = { ...secret, keyNames: ['password', 'user'] }
  await open('Values')
  await fill('Value 1', 'private-canary')
  await leaveWindow(true)
  await wait(4 * minutes)
  await returnToWindow()
  // The next absence starts its own five minutes.
  await wait(10 * minutes)
  await fill('Value 2', 'second-canary')
  await leaveWindow()
  await wait(4 * minutes)
  await returnToWindow()
  expect(field('Value 1').value).toBe('private-canary')
  expect(text()).not.toContain('were cleared')
  const outside =
    JSON.stringify({ ...localStorage, ...sessionStorage }) +
    window.location.href +
    JSON.stringify(
      querySession.client
        .getQueryCache()
        .getAll()
        .map((query) => query.state),
    )
  expect(outside).not.toContain('canary')
  await submit()
  await click('Replace values')
  expect(JSON.parse(writes()[0][1]!.body as string).values).toEqual({
    password: 'private-canary',
    user: 'second-canary',
  })
})

it('clears old values on return when the timer of a hidden tab did not run', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await leaveWindow(true)
  sleep(5 * minutes)
  expect(field('Value 1').value).toBe('private-canary')
  await showTab()
  expect(field('Value 1').value).toBe('')
  expect(text()).toContain(awayNotice)
})

it('counts from the first loss of focus', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await leaveWindow()
  sleep(3 * minutes)
  await leaveWindow(true)
  sleep(2 * minutes)
  await returnToWindow()
  expect(field('Value 1').value).toBe('')
})

it.each([0, 4])('does not trust a clock that was set back after %i minutes away', async (after) => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await leaveWindow()
  await wait(after * minutes)
  expect(field('Value 1').value).toBe('private-canary')
  sleep(-3 * minutes)
  await wait(1000)
  expect(field('Value 1').value).toBe('')
  expect(text()).toContain(awayNotice)
})

it.each([true, false])(
  'stops the countdown in a visible tab only with the focus (%s)',
  async (withFocus) => {
    await open('Values')
    await fill('Value 1', 'private-canary')
    await leaveWindow(true)
    await wait(4 * minutes)
    focused = withFocus
    await showTab()
    await wait(minutes)
    expect(field('Value 1').value).toBe(withFocus ? 'private-canary' : '')
  },
)

it('sends no value that became too old without any event', async () => {
  await render()
  await click('New secret')
  await fill('Name', 'new-key')
  await fill('Key 1', 'password')
  await fill('Value 1', 'private-canary')
  await leaveWindow()
  sleep(5 * minutes)
  await submit()
  expect(field('Value 1').value).toBe('')
  expect(text()).toContain(awayNotice)

  await returnToWindow()
  await click('Secrets')
  await click('Discard and continue')
  await click('application-keys')
  await click('Values')
  await fill('Value 1', 'private-canary')
  await submit()
  await leaveWindow()
  sleep(5 * minutes)
  await click('Replace values')
  expect(container.querySelector('dialog[open]')).toBeNull()
  expect(field('Value 1').value).toBe('')
  expect(writes()).toHaveLength(0)
})

it('checks the time only while there is something to clear', async () => {
  await open('Values')
  const idle = vi.getTimerCount()
  await leaveWindow()
  expect(vi.getTimerCount()).toBe(idle)
  await returnToWindow()
  await fill('Value 1', 'private-canary')
  expect(vi.getTimerCount()).toBe(idle)
  await leaveWindow()
  expect(vi.getTimerCount()).toBe(idle + 1)
  await returnToWindow()
  expect(vi.getTimerCount()).toBe(idle)
  await leaveWindow()
  await wait(5 * minutes)
  expect(field('Value 1').value).toBe('')
  expect(vi.getTimerCount()).toBe(idle)
})

it('clears at once in another section while away, and does not count that absence later', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await leaveWindow()
  await click('Overview')
  expect(container.querySelector<HTMLInputElement>('input[type=password]')!.value).toBe('')
  await returnToWindow()
  sleep(5 * minutes)
  await click('Values')
  expect(text()).toContain('The values were cleared because you left the form.')
  await fill('Value 1', 'private-canary')
  await wait(minutes)
  expect(field('Value 1').value).toBe('private-canary')
})

it.each(['tenant', 'permission'])('clears at once when the %s changes while away', async (what) => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await leaveWindow()
  if (what === 'tenant') await render('Owner', 'beta')
  else await render('Viewer')
  expect(container.querySelector<HTMLInputElement>('input[type=password]')?.value ?? '').toBe('')
})

it('clears at once when the browser leaves the page', async () => {
  await open('Values')
  await fill('Value 1', 'private-canary')
  await act(async () => window.dispatchEvent(new Event('pagehide')))
  await act(async () => window.dispatchEvent(new Event('pageshow')))
  expect(field('Value 1').value).toBe('')
  expect(text()).toContain('The values were cleared because you left the form.')
})

it.each(['accepted', 'refused', 'failed'])(
  'finishes a replacement that is %s while the person is away for more than 5 minutes',
  async (result) => {
    await open('Values')
    await fill('Value 1', 'private-canary')
    await submit()
    const baseline = fetchMock.getMockImplementation()!
    let answer!: (response: Response) => void
    const held = new Promise<Response>((resolve) => {
      answer = resolve
    })
    fetchMock.mockImplementation((input, init) =>
      String(input).endsWith('/values') ? held : baseline(input, init),
    )
    await click('Replace values')
    await leaveWindow(true)
    await wait(6 * minutes)
    expect(writes()[0][1]!.signal!.aborted).toBe(false)
    const input = container.querySelector<HTMLInputElement>('input[type=password]')!
    expect(input.value).toBe('')
    if (result !== 'failed') secret = { ...secret, currentVersion: 2, revision: 2 }
    await act(async () =>
      answer(
        result === 'accepted'
          ? new Response(JSON.stringify({ id: 'secret', revision: 2 }))
          : result === 'refused'
            ? new Response(JSON.stringify({ code: 'secrets.version-changed' }), { status: 412 })
            : new Response(JSON.stringify({ code: 'secrets.encryption-unavailable' }), {
                status: 503,
              }),
      ),
    )
    await returnToWindow()
    await act(async () => querySession.client.refetchQueries())
    expect(writes()).toHaveLength(1)
    if (result === 'accepted') {
      expect(text()).toContain('Version 2 was saved.')
      expect(text()).not.toContain('were cleared')
      return
    }
    expect(text()).toContain(awayNotice)
    expect(text()).toContain(
      result === 'refused'
        ? 'The secret was changed in the meantime.'
        : 'vPole cannot encrypt values at the moment.',
    )
  },
)

it('opens the secret whose creation finished while the person was away', async () => {
  await render()
  await click('New secret')
  await fill('Name', 'new-key')
  await fill('Key 1', 'password')
  await fill('Value 1', 'private-canary')
  const baseline = fetchMock.getMockImplementation()!
  let answer!: (response: Response) => void
  const held = new Promise<Response>((resolve) => {
    answer = resolve
  })
  fetchMock.mockImplementation((input, init) =>
    init?.method === 'POST' ? held : baseline(input, init),
  )
  await submit()
  await leaveWindow()
  await wait(6 * minutes)
  expect(field('Value 1').value).toBe('')
  await act(async () => answer(new Response(JSON.stringify({ id: 'secret', revision: 1 }))))
  expect(window.location.pathname).toBe('/secrets/secret')
})

/** Two certificates in one value, as in the file of an own authority. */
const bundle = ['first', 'second']
  .map((body) => `-----BEGIN CERTIFICATE-----\n${body}-canary\n-----END CERTIFICATE-----\n`)
  .join('')
/** What a browser does with a pasted text that the page does not handle: a password field drops the breaks. */
const paste = (name: string, value: string) =>
  act(async () => {
    const input = field(name) as HTMLInputElement
    const event = Object.assign(new Event('paste', { bubbles: true, cancelable: true }), {
      clipboardData: { getData: () => value },
    })
    if (!input.dispatchEvent(event) || input.readOnly) return
    input.setRangeText(value.replaceAll('\n', ''))
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
const describedBy = (name: string) =>
  field(name)
    .getAttribute('aria-describedby')
    ?.split(' ')
    .map((id) => document.getElementById(id)?.textContent)
    .join(' ')
const created = () =>
  JSON.parse(fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')![1]!.body as string)
    .values
/** The page as text, with what its fields hold. */
const everything = () =>
  container.innerHTML +
  [...container.querySelectorAll<HTMLInputElement>('input,textarea')].map(({ value }) => value)

it('keeps the lines of a pasted value without showing it', async () => {
  await render()
  await click('New secret')
  await fill('Name', 'authority')
  await fill('Key 1', 'ca')
  await paste('Value 1', bundle.replaceAll('\n', '\r\n'))
  expect(field('Value 1')).toMatchObject({ type: 'password', readOnly: true })
  expect(describedBy('Value 1')).toContain('6 lines.')
  expect(everything()).not.toContain('canary')

  await click('Show value 1')
  expect(field('Value 1').tagName).toBe('TEXTAREA')
  expect(field('Value 1').value).toBe(bundle)
  await click('Hide value 1')
  expect(everything()).not.toContain('canary')
  await submit()
  expect(created()).toEqual({ ca: bundle })
})

it('replaces a hidden value with several lines as a whole', async () => {
  await render()
  await click('New secret')
  await fill('Name', 'authority')
  await fill('Key 1', 'ca')
  await paste('Value 1', bundle)
  await paste('Value 1', 'a\nb')
  expect(describedBy('Value 1')).toContain('2 lines.')
  // What a terminal copies: the break at the end is no part of the value.
  await paste('Value 1', 'token\n')
  expect(field('Value 1')).toMatchObject({ value: 'token', readOnly: false })
  await submit()
  expect(created()).toEqual({ ca: 'token' })
})

it('edits a shown value with its lines and saves a line without the break at its end', async () => {
  await render()
  await click('New secret')
  await fill('Name', 'authority')
  await fill('Key 1', 'ca')
  await fill('Value 1', 'one')
  await click('Show value 1')
  await fill('Value 1', 'one\ntwo\n')
  await click('Add key')
  await fill('Key 2', 'token')
  await click('Show value 2')
  await fill('Value 2', 'three\n')
  await submit()
  expect(created()).toEqual({ ca: 'one\ntwo\n', token: 'three' })
})

it('shows only the value of its own button, also when another row is removed', async () => {
  await render()
  await click('New secret')
  await fill('Value 1', 'first-canary')
  await click('Add key')
  await fill('Value 2', 'second-canary')
  await click('Show value 2')
  expect(field('Value 1').type).toBe('password')
  expect(field('Value 2').value).toBe('second-canary')
  expect(container.querySelectorAll('[aria-label="Hide value 2"]')).toHaveLength(1)
  expect(text()).toContain('The value 2 is shown.')
  await click('Remove key 1')
  expect(field('Value 1')).toMatchObject({ type: 'textarea', value: 'second-canary' })
  await click('Add key')
  expect(field('Value 2').type).toBe('password')
})

it.each(['away', 'left'])('clears and hides a shown value: %s', async (reason) => {
  await open('Values')
  await paste('Value 1', bundle)
  await click('Show value 1')
  if (reason === 'away') {
    await leaveWindow()
    await wait(5 * minutes)
  } else {
    await click('Overview')
    expect(everything()).not.toContain('canary')
    await click('Values')
  }
  expect(field('Value 1')).toMatchObject({ type: 'password', value: '', readOnly: false })
  expect(everything()).not.toContain('canary')
})

it('hides an empty value again after the form was left', async () => {
  await open('Values')
  await click('Show value 1')
  await click('Overview')
  await click('Values')
  expect(field('Value 1').type).toBe('password')
  expect(text()).not.toContain('cleared because')
})

it('names the button after a declared key and can empty a value with several lines', async () => {
  secret = {
    ...secret,
    keyNames: ['ca'],
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://example.com/repository',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  }
  await open('Values')
  await paste('ca', bundle)
  await click('Use empty value')
  expect(text()).toContain('Empty value selected')
  expect(field('ca')).toMatchObject({ type: 'password', value: '', readOnly: false })
  await click('Show value of ca')
  expect(field('ca').type).toBe('textarea')
})
