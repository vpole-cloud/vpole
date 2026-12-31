// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster, pausedCluster } from '../../test/cluster'
import { inMenu } from '../../test/inMenu'
import { chooseTenantInMenu } from '../../test/tenantMenu'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { observed, reread, startReread } from '../../test/observedPage'
import { createTestApp } from '../../test/TestApp'
import { jsonResponse as json, strictFetch } from '../../test/http'
import { resourceGroup, webService } from '../../test/fixtures'
import { requiredLabels } from '../../test/requiredLabels'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { TestAppShell } from '../../test/tenantAccess'
import { overrideTenantAccess, withTenantAccess } from '../../test/tenantAccessFetch'
import { withoutTelemetry } from '../../test/telemetryFetch'
import { accessFor } from '../../test/permissionCatalog'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { guideModule } from '../guide/GuideModule'
import { webServicesModule } from './WebServicesModule'
import { NewWebServicePage } from './NewWebServicePage'
import { WebServicePage } from './WebServicePage'
import { WebServicesListPage } from './WebServicesListPage'
import type { IsolationScope, WebService, WebServiceDeployment } from '../../types'

const registry = createAppRegistry([
  guideModule,
  {
    ...webServicesModule,
    views: webServicesModule.views.map((view) => ({
      ...view,
      component: observed(WebServicesListPage),
      pages: {
        new: observed(NewWebServicePage),
        resource: { ...view.pages!.resource!, component: observed(WebServicePage) },
      },
    })),
  },
  {
    id: 'test-others',
    // The pages that a service links to.
    views: ['Resource groups', 'Domains', 'Secrets', 'Integrations', 'GitOps', 'Activity'].map(
      (label) => {
        const id = label.toLowerCase().replace(' ', '-')
        return {
          id,
          label,
          path: `/${id}`,
          navigation: inMenu,
          component: () => <p>{id === 'resource-groups' ? 'Group provider' : label}</p>,
          access: 'tenant' as const,
        }
      },
    ),
  },
])
const group = resourceGroup()
const scope = (id: string, resourceGroupId = group.id, isDefault = false): IsolationScope => ({
  id,
  resourceGroupId,
  name: isDefault ? 'default' : 'Production',
  isDefault,
  lifecycle: 'active',
  revision: 1,
  createdAtUtc: '',
  updatedAtUtc: '',
})
const service = webService()
const secondService: WebService = { ...service, id: 'second', name: 'worker' }
let root: Root
let container: HTMLDivElement
let created: boolean
let paused = false
let failCreate: boolean
let failUpdate: boolean
let pendingCreate: Promise<Response> | null
let records: Map<string, WebService>
const selectTenant = vi.fn()
const requests = strictFetch()
const fetchMock = requests.fetch
/** The version of the service that a write names. */
const seenBy = (init?: RequestInit) => new Headers(init?.headers).get('If-Match')
const page = (items: unknown[]) => ({ items, totalCount: items.length, pageNumber: 1, pageSize: 8 })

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
  window.history.replaceState({}, '', '/web-services')
  ;({ container, root } = createTestApp())
  created = false
  failCreate = false
  paused = false
  failUpdate = false
  pendingCreate = null
  records = new Map([
    [service.id, service],
    [secondService.id, secondService],
  ])
  selectTenant.mockReset()
  requests.reset()
  fetchMock.mockImplementation((url, init) => {
    const path = new URL(String(url), 'http://localhost').pathname
    if (path.endsWith('/web-services') && init?.method === 'POST') {
      if (pendingCreate) return pendingCreate
      if (failCreate)
        return Promise.resolve(new Response('This name already exists.', { status: 409 }))
      created = true
      return json({ id: service.id, placement: service.placement })
    }
    if (path.endsWith('/web-services')) return json(page(created ? [...records.values()] : []))
    if (path.endsWith('/deletion')) return json({ confirmation: null, visible: [], hiddenCount: 0 })
    const match = path.match(/\/web-services\/([^/]+)$/)
    if (match) {
      // Reads take the ID and writes the name.
      const resource = init?.method
        ? [...records.values()].find(({ name }) => name === match[1])
        : records.get(match[1])
      if (!resource)
        return Promise.resolve(
          new Response('This service was removed or is unavailable.', { status: 404 }),
        )
      if (init?.method === 'PUT') {
        if (failUpdate)
          return Promise.resolve(
            new Response('Configuration changed. Refresh and retry.', { status: 409 }),
          )
        if (seenBy(init) !== `"${resource.id}.${resource.configurationRevision}"`)
          return json({ title: 'Changed', code: 'web-services.revision-changed' }, 412)
        const request = JSON.parse(init.body as string)
        const updated = {
          ...resource,
          activeRevision: resource.activeRevision + 1,
          configurationRevision: resource.configurationRevision + 1,
          spec: { ...resource.spec, ...request.spec },
        }
        records.set(resource.id, updated)
        return json({
          id: updated.id,
          resourceRevision: updated.activeRevision,
          placement: updated.placement,
        })
      }
      return json(resource)
    }
    if (path.endsWith('/changes'))
      return json({ items: [], nextCursor: null, buildsIncluded: true })
    if (path.includes('/changes/')) return json({ code: 'web-services.change-not-found' }, 404)
    if (path.endsWith('/hostnames') || path.endsWith('/domain-zones')) return json([])
    if (path.endsWith('/audit-records/resource')) return json({ items: [], nextCursor: null })
    if (path.endsWith('/diagnostics'))
      return json({
        deploymentId: service.placement!.deploymentId,
        resourceType: 'pole/web-service',
        resourceId: service.id,
        deploymentRevision: service.placement!.deploymentRevision,
        desiredGeneration: service.placement!.desiredGeneration,
        checkedAtUtc: new Date().toISOString(),
        diagnostics: {
          kind: 'Available',
          instances: [],
          instancesTruncated: false,
          events: [],
          eventsTruncated: false,
        },
      })
    if (/\/resource-groups\/[^/]+\/connections$/.test(path))
      return json({ items: [], pageNumber: 1, pageSize: 200, totalCount: 0 })
    if (path.endsWith('/resource-groups')) return json(page([group]))
    if (path.endsWith(`/resource-groups/${group.id}`)) return json(group)
    if (path.endsWith('/cluster')) return json(paused ? pausedCluster : openCluster)
    if (path.endsWith('/compute-profiles/available'))
      return json([
        {
          id: 'profile',
          technicalName: 'small',
          displayName: 'Default',
          isDefault: true,
          resources: { requests: { cpuMillis: 100, memoryMi: 128 } },
        },
      ])
    if (path.endsWith('/releases')) return json({ activeRevision: 1, releases: page([]) })
    if (path.endsWith('/source-build-jobs')) return json(page([]))
    if (path.endsWith('/isolation-scopes')) return json([scope('default-id', group.id, true)])
    if (
      path.endsWith('/source-build-configurations') ||
      path.endsWith('/git-provider-connections') ||
      path.endsWith('/source-repositories')
    )
      return json([])
    if (path === '/api/v1/resource-deployments/deployment/observation')
      return json({
        deploymentId: 'deployment',
        deploymentRevision: 1,
        desiredGeneration: 1,
        checkedAtUtc: new Date().toISOString(),
        observation: { kind: 'Unavailable', reason: 'Unsupported' },
      })
    if (path === '/api/v1/resource-connections/endpoints')
      return json({
        endpoints: [],
        availability: 'Unsupported',
        topology: { status: 'NotEvaluated' },
      })
    return requests.unhandled(url, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(withoutTelemetry(fetchMock)))
})
afterEach(async () => {
  await act(async () => {
    root.unmount()
  })
  container.remove()
  vi.unstubAllGlobals()
  requests.verify()
})

function render(
  tenantId = 'alpha',
  role: 'Owner' | 'Viewer' = 'Owner',
  userId = 'user',
  token = 'test-token',
  lost = false,
) {
  const tenant = { id: tenantId, name: tenantId, role, isDefault: true }
  root.render(
    <TestAppShell
      registry={registry}
      api={{ baseUrl: 'http://localhost', token }}
      auth={{
        userId,
        isPlatformAdmin: false,
        logout: () => {},
      }}
      tenants={{
        items: [tenant, ...(tenantId === 'beta' ? [] : [{ ...tenant, id: 'beta', name: 'beta' }])],
        activeTenant: lost ? null : tenant,
        activeTenantId: lost ? 'lost' : tenantId,
        status: 'success',
        error: '',
        selectTenant,
      }}
    />,
  )
}
/** Switches the tenant like a user, who also confirms that a draft is lost. */
async function chooseTenant(id: string) {
  selectTenant.mockImplementationOnce((tenantId: string) => render(tenantId))
  await chooseTenantInMenu(container, id)
  if (container.querySelector('dialog')) await click('Discard and continue')
  expect(selectTenant).toHaveBeenLastCalledWith(id)
}
const visible = (element: Element) => !element.closest('[hidden]')
const button = (label: string) =>
  [
    ...(container.querySelector('dialog') ?? container).querySelectorAll<HTMLButtonElement>(
      'button',
    ),
  ].find(
    (node) =>
      visible(node) && (node.textContent === label || node.getAttribute('aria-label') === label),
  )!
const click = async (label: string) => {
  await settle()
  await act(async () => {
    const action = [
      ...(container.querySelector('dialog') ?? container).querySelectorAll<
        HTMLButtonElement | HTMLAnchorElement
      >('button, a'),
    ].find(
      (node) =>
        visible(node) &&
        // A section with a draft says so after its name.
        (node.textContent?.replace(' ●, unsaved changes', '') === label ||
          node.getAttribute('aria-label') === label),
    )
    if (!action) throw new Error(`Nothing to click with the name “${label}”.`)
    action.click()
  })
  await settle()
}
/** Lets the pages load and answer; a test with fake timers advances them itself. */
const settle = async () => {
  if (vi.isFakeTimers()) return
  for (let i = 0; i < 6; i++)
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0))
    })
}
const openService = async (section = 'configuration', id = service.id) => {
  window.history.replaceState({}, '', `/web-services/${id}/${section}`)
  await act(async () => render())
  await settle()
}
const openList = async () => {
  await act(async () => render())
  await settle()
}
const configurationIsDirty = () =>
  container
    .querySelector('a[href$="/service/configuration"]')!
    .textContent!.includes('unsaved changes')
/** A field by the text of its label. */
const setting = (label: string) =>
  [...container.querySelectorAll('.field')]
    .find((field) => visible(field) && field.querySelector('.field__label')?.textContent === label)!
    .querySelector<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>(
      'input, select, textarea',
    )!
const textInput = (placeholder: string) =>
  [...container.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>('input, textarea')].find(
    (node) => visible(node) && node.placeholder === placeholder,
  )!
async function fill(
  input: HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement,
  value: string,
) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(input), 'value')!.set!.call(input, value)
    const type = input instanceof HTMLSelectElement ? 'change' : 'input'
    input.dispatchEvent(new Event(type, { bubbles: true }))
  })
}
async function fillCreateForm() {
  await click('New service')
  await fillForm()
}

async function fillForm() {
  // More settings follow, when something in them needs the user.
  expect(requiredLabels(container).slice(0, 7)).toEqual([
    'Registry',
    'Image',
    'Tag',
    'Name',
    'Resource group',
    'Application port',
    'Who can open it',
  ])
  await fill(setting('Registry'), 'docker.io')
  await fill(setting('Image'), 'library/nginx')
  await fill(setting('Name'), 'sample')
  await fill(setting('Resource group'), group.id)
  await settle()
}
async function openMoreSettings() {
  const more = container.querySelector<HTMLDetailsElement>('details.disclosure')!
  if (!more.open) await act(async () => more.querySelector('summary')!.click())
}
async function submit() {
  await act(async () => {
    ;[...container.querySelectorAll('form')]
      .find(visible)!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
  })
  await settle()
}

it('shows backend field validation beside editable service input and retains the failed draft', async () => {
  const base = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((url, init) =>
    init?.method === 'POST' && String(url).endsWith('/web-services')
      ? Promise.resolve(
          new Response(
            JSON.stringify({
              title: 'Validation failed',
              errors: {
                'Body.Name': ['Choose a unique service name.'],
                'Body.Spec.Image.Name': ['Image was rejected.'],
              },
            }),
            { status: 400 },
          ),
        )
      : base(url, init),
  )
  await act(async () => render())
  await fillCreateForm()
  await submit()
  expect(setting('Name').value).toBe('sample')
  expect(setting('Name').getAttribute('aria-invalid')).toBe('true')
  expect(setting('Image').getAttribute('aria-invalid')).toBe('true')
  expect(container.textContent).toContain('Choose a unique service name.')
  expect(container.textContent).toContain('Image was rejected.')
  expect(container.textContent).not.toContain('"errors"')
})

it('lists active isolation scopes by name and sends the chosen identity with tenant headers', async () => {
  const base = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((url, init) =>
    String(url).endsWith('/isolation-scopes')
      ? json([
          scope('default-id', group.id, true),
          scope('production-id'),
          { ...scope('deleting-id'), name: 'Deleting', lifecycle: 'deleting' },
          scope('foreign-id', 'another-group'),
        ])
      : base(url, init),
  )
  await act(async () => {
    render()
  })
  await fillCreateForm()
  await openMoreSettings()
  const selector = setting('Isolation scope') as HTMLSelectElement
  expect([...selector.options].map((option) => option.textContent)).toEqual([
    'default (default)',
    'Production',
  ])
  expect(selector.value).toBe('default-id')
  const scopeRequest = fetchMock.mock.calls.find(([url]) =>
    String(url).endsWith('/resource-groups/group/isolation-scopes'),
  )!
  expect(scopeRequest[1]!.headers).toMatchObject({
    Authorization: 'Bearer test-token',
    'X-Pole-Tenant-ID': 'alpha',
  })
  await act(async () => {
    selector.value = 'production-id'
    selector.dispatchEvent(new Event('change', { bubbles: true }))
  })
  await submit()
  const [, request] = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')!
  expect(JSON.parse(request!.body as string).placement.isolationScope).toBe('Production')
})

it('resets scope selection on a group change and ignores late choices from the previous group', async () => {
  const base = fetchMock.getMockImplementation()!
  let finishOther!: (response: Response) => void
  const pendingOther = new Promise<Response>((resolve) => {
    finishOther = resolve
  })
  fetchMock.mockImplementation((url, init) => {
    const path = new URL(String(url)).pathname
    if (path.endsWith('/resource-groups'))
      return json(page([group, { ...group, id: 'other', name: 'Other group' }]))
    if (path.endsWith('/other/isolation-scopes')) return pendingOther
    if (path.endsWith('/group/isolation-scopes'))
      return json([scope('default-id', group.id, true), scope('production-id')])
    return base(url, init)
  })
  await act(async () => {
    render()
  })
  await fillCreateForm()
  await openMoreSettings()
  const selector = setting('Isolation scope') as HTMLSelectElement
  const groupSelector = [...container.querySelectorAll('select')].find((select) =>
    select.querySelector('option[value="other"]'),
  )!
  await act(async () => {
    selector.value = 'production-id'
    selector.dispatchEvent(new Event('change', { bubbles: true }))
  })
  await act(async () => {
    groupSelector.value = 'other'
    groupSelector.dispatchEvent(new Event('change', { bubbles: true }))
  })
  expect(selector.value).toBe('')
  await submit()
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  await act(async () => {
    groupSelector.value = group.id
    groupSelector.dispatchEvent(new Event('change', { bubbles: true }))
  })
  await act(async () => {
    finishOther(
      new Response(JSON.stringify([scope('other-id', 'other')]), {
        headers: { 'Content-Type': 'application/json' },
      }),
    )
  })
  await settle()
  expect([...selector.options].map((option) => option.value)).toEqual([
    'default-id',
    'production-id',
  ])
  expect(selector.value).toBe('default-id')
  const request = fetchMock.mock.calls.find(([url]) =>
    String(url).endsWith('/other/isolation-scopes'),
  )!
  expect(request[1]!.signal!.aborted).toBe(true)
})

it('creates nothing while the scopes are not known, and lets the user read them again', async () => {
  const base = fetchMock.getMockImplementation()!
  let failScopes = true
  fetchMock.mockImplementation((url, init) =>
    String(url).endsWith('/isolation-scopes') && failScopes
      ? Promise.resolve(new Response('Scope list unavailable.', { status: 503 }))
      : base(url, init),
  )
  await act(async () => {
    render()
  })
  await fillCreateForm()
  await submit()
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  failScopes = false
  await click('Refresh choices')
  expect(setting('Isolation scope').value).toBe('default-id')
  await submit()
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(true)
})
const visibleText = () => {
  const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT)
  const text: string[] = []
  while (walker.nextNode()) {
    if (walker.currentNode.parentElement && visible(walker.currentNode.parentElement))
      text.push(walker.currentNode.textContent ?? '')
  }
  return text.join(' ')
}

async function traverseHistory(delta: number, events = 1) {
  await act(async () => {
    await new Promise<void>((resolve) => {
      const listener = () => {
        if (--events === 0) {
          window.removeEventListener('popstate', listener)
          resolve()
        }
      }
      window.addEventListener('popstate', listener)
      window.history.go(delta)
    })
  })
}

it('opens an exact address, keeps a draft through Back and Forward and drops it on Reload', async () => {
  window.history.replaceState({}, '', '/web-services/second/configuration')
  await act(async () => render('beta'))
  await settle()
  const [, request] = fetchMock.mock.calls.find(([url]) =>
    String(url).endsWith('/web-services/second'),
  )!
  expect(request!.headers).toMatchObject({ 'X-Pole-Tenant-ID': 'beta' })
  await fill(setting('Tag'), 'private-draft')
  await click('Deployments')
  expect(window.location.pathname).toBe('/web-services/second/deployments')
  await traverseHistory(-1)
  expect(setting('Tag').value).toBe('private-draft')
  await traverseHistory(1)
  expect(visibleText()).toContain('No deployments yet')
  expect(JSON.stringify({ ...localStorage })).not.toContain('private-draft')
  await act(async () => {
    root.unmount()
    root = createRoot(container)
    render('beta')
  })
  await settle()
  expect(visibleText()).toContain('No deployments yet')
  await click('Configuration')
  expect(setting('Tag').value).toBe('stable')
})

it('keeps Back/Forward entries when cancelling departure from a dirty view', async () => {
  created = true
  await act(async () => {
    render()
  })
  await click('Resource groups')
  await click('Web services')
  await click('sample')
  await click('Configuration')
  // Reload keeps the history index, so cancellation traverses back to the right entry.
  await act(async () => {
    root.unmount()
    root = createRoot(container)
    render()
  })
  await fill(setting('Tag'), 'keep')
  const currentUrl = window.location.href
  const length = window.history.length
  const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
  await traverseHistory(-3, 2)
  expect(window.location.href).toBe(currentUrl)
  expect(window.history.length).toBe(length)
  expect(setting('Tag').value).toBe('keep')
  confirm.mockReturnValue(true)
  await traverseHistory(-3)
  expect(visibleText()).toContain('Group provider')
  await traverseHistory(1)
  expect(visibleText()).toContain('A web service runs your code')
  confirm.mockRestore()
})

it('does not issue resource reads after the user lost the tenant of the browser tab', async () => {
  window.history.replaceState({}, '', '/web-services/service')
  await act(async () => {
    render('alpha', 'Owner', 'user', 'test-token', true)
  })
  expect(visibleText()).toContain('This tenant is unavailable to your account.')
  expect(fetchMock).not.toHaveBeenCalled()
  expect(selectTenant).not.toHaveBeenCalled()
  expect(
    container.querySelector('[data-testid="tenant-menu"] button')?.getAttribute('aria-label'),
  ).toBe('Tenant: Select a tenant')
  await chooseTenant('beta')
  expect(visibleText()).toContain('A web service runs your code')
  expect(window.location.pathname).toBe('/web-services')
})

it('paginates and searches across the server inventory, restoring the page through history', async () => {
  const base = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((url, init) => {
    const request = new URL(String(url))
    if (request.pathname.endsWith('/web-services') && !init?.method) {
      const number = Number(request.searchParams.get('pageNumber'))
      const size = Number(request.searchParams.get('pageSize'))
      const search = request.searchParams.get('search') ?? ''
      const all = [...records.values()].filter((item) => item.name.includes(search))
      return json({
        items: all.slice((number - 1) * size, number * size),
        totalCount: all.length,
        pageNumber: number,
        pageSize: size,
      })
    }
    return base(url, init)
  })
  window.history.replaceState({}, '', '/web-services?pageSize=1')
  await act(async () => {
    render()
  })
  expect(visibleText()).toContain('Page 1 of 2')
  await click('Next page')
  expect(visibleText()).toContain('worker')
  expect(visibleText()).not.toContain('sample')
  expect(new URLSearchParams(window.location.search).get('page')).toBe('2')
  await traverseHistory(-1)
  expect(visibleText()).toContain('Page 1 of 2')
  await traverseHistory(1)
  expect(visibleText()).toContain('Page 2 of 2')
  await fill(textInput('Find by name or service ID'), 'sample')
  await click('Search')
  expect(visibleText()).toContain('Page 1 of 1')
  expect(visibleText()).toContain('sample')
  const [url, init] = fetchMock.mock.calls
    .filter(([url]) => new URL(String(url)).pathname.endsWith('/web-services'))
    .at(-1)!
  expect(new URL(String(url)).searchParams.get('search')).toBe('sample')
  expect(init!.headers).toMatchObject({
    Authorization: 'Bearer test-token',
    'X-Pole-Tenant-ID': 'alpha',
  })
  // Search has fewer pages; its old count must not clamp the page restored by Back.
  await traverseHistory(-1)
  expect(visibleText()).toContain('Page 2 of 2')
  expect(visibleText()).toContain('worker')
  expect(textInput('Find by name or service ID').value).toBe('')
  await traverseHistory(1)
  expect(visibleText()).toContain('Page 1 of 1')
  expect(textInput('Find by name or service ID').value).toBe('sample')
})

it('ignores a late prior-page response and keeps loaded results when refresh fails', async () => {
  const base = fetchMock.getMockImplementation()!
  let finish!: (response: Response) => void
  const pending = new Promise<Response>((resolve) => {
    finish = resolve
  })
  let fail = false
  fetchMock.mockImplementation((url, init) => {
    const request = new URL(String(url))
    if (request.pathname.endsWith('/web-services') && !init?.method) {
      if (fail)
        return Promise.resolve(new Response('Inventory temporarily unavailable.', { status: 503 }))
      if (request.searchParams.get('pageNumber') === '2') return pending
      return json({ items: [service], totalCount: 2, pageNumber: 1, pageSize: 1 })
    }
    return base(url, init)
  })
  window.history.replaceState({}, '', '/web-services?pageSize=1')
  await act(async () => {
    render()
  })
  await click('Next page')
  const [, request] = fetchMock.mock.calls.find(([url]) => String(url).includes('pageNumber=2'))!
  await click('Previous page')
  expect(request!.signal!.aborted).toBe(true)
  await act(async () => {
    finish(
      new Response(
        JSON.stringify({ items: [secondService], totalCount: 2, pageNumber: 2, pageSize: 1 }),
      ),
    )
  })
  expect(visibleText()).not.toContain('worker')
  fail = true
  await reread()
  expect(visibleText()).toContain('Inventory temporarily unavailable.')
  expect(visibleText()).toContain('sample')
  fail = false
  await click('Try again')
  expect(visibleText()).not.toContain('Inventory temporarily unavailable.')
})

it('clamps a stale empty page', async () => {
  window.history.replaceState({}, '', '/web-services?page=99')
  await act(async () => {
    render()
  })
  expect(new URLSearchParams(window.location.search).get('page')).toBe('1')
})

it('aborts a pending inventory on tenant change and does not accept its late response', async () => {
  const base = fetchMock.getMockImplementation()!
  let finish!: (response: Response) => void
  const pending = new Promise<Response>((resolve) => {
    finish = resolve
  })
  fetchMock.mockImplementation((url, init) => {
    if (new URL(String(url)).pathname.endsWith('/web-services') && !init?.method) {
      return (init!.headers as Record<string, string>)['X-Pole-Tenant-ID'] === 'alpha'
        ? pending
        : json(page([secondService]))
    }
    return base(url, init)
  })
  await act(async () => {
    render()
  })
  const [, oldRequest] = fetchMock.mock.calls.find(([url]) =>
    new URL(String(url)).pathname.endsWith('/web-services'),
  )!
  await chooseTenant('beta')
  expect(oldRequest!.signal!.aborted).toBe(true)
  expect(visibleText()).toContain('worker')
  await act(async () => {
    finish(new Response(JSON.stringify(page([service]))))
  })
  expect(visibleText()).not.toContain('sample')
  expect(window.location.search).toBe('')
})

it('does not expose a creation form through a direct URL for a Viewer', async () => {
  window.history.replaceState({}, '', '/web-services/new')
  await act(async () => {
    render('alpha', 'Viewer')
  })
  await settle()
  expect(visibleText()).toContain('Your tenant access cannot create this resource.')
  expect(container.querySelector('form:not(.inventory-search)')).toBeNull()
})

it('stays where the user went while a creation request is completing', async () => {
  created = true
  let finish!: (response: Response) => void
  pendingCreate = new Promise<Response>((resolve) => {
    finish = resolve
  })
  await openList()
  await fillCreateForm()
  await submit()
  await click('Web services')
  await click('Discard and continue')
  await click('worker')
  await click('Configuration')
  await fill(setting('Tag'), 'opened-during-create')
  await act(async () => {
    finish(new Response(JSON.stringify({ id: service.id, placement: service.placement })))
  })
  await settle()
  expect(window.location.pathname).toBe('/web-services/second/configuration')
  expect(setting('Tag').value).toBe('opened-during-create')
})

it('deletes a service only after confirmation and says that it is being deleted', async () => {
  const base = fetchMock.getMockImplementation()!
  const deletions = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'DELETE')
  fetchMock.mockImplementation((url, init) => {
    if (init?.method !== 'DELETE') return base(url, init)
    records.set(service.id, { ...service, lifecycle: 'Deleting' })
    return Promise.resolve(new Response(null, { status: 202 }))
  })
  await openService('overview')
  await click('More actions')
  await click('Delete service')
  expect(container.querySelector('dialog')?.textContent).toContain('Delete sample?')
  expect(deletions()).toHaveLength(0)
  await click('Delete service')
  expect(deletions().map(([url]) => new URL(String(url)).pathname)).toEqual([
    '/api/v1/web-services/sample',
  ])
  expect(seenBy(deletions()[0][1])).toBe('"service.1"')
  expect(visibleText()).toContain('This service is being deleted.')
  expect(button('More actions')).toBeUndefined()
})

it('asks again when the service or its connections changed before the deletion', async () => {
  const base = fetchMock.getMockImplementation()!
  const deletions = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'DELETE')
  let confirmation = 'first'
  let refusal: [string, number] = ['web-services.connections-not-confirmed', 409]
  fetchMock.mockImplementation((url, init) => {
    if (String(url).endsWith('/deletion'))
      return json({ confirmation, visible: [], hiddenCount: confirmation === 'first' ? 1 : 2 })
    return init?.method === 'DELETE'
      ? json({ title: 'Refused', code: refusal[0] }, refusal[1])
      : base(url, init)
  })
  await openService('overview')
  await click('More actions')
  await click('Delete service')
  expect(container.querySelector('dialog')?.textContent).toContain('removes 1 connection in')
  confirmation = 'second'
  await click('Delete service')
  expect(container.querySelector('dialog')?.textContent).toContain('removes 2 connections in')

  refusal = ['web-services.revision-changed', 412]
  records.set(service.id, { ...service, activeRevision: 2, configurationRevision: 2 })
  await click('Delete service')
  await click('Delete service')
  expect(
    deletions().map(([url, init]) => [
      new URL(String(url)).searchParams.get('confirmedConnections'),
      seenBy(init),
    ]),
  ).toEqual([
    ['first', '"service.1"'],
    ['second', '"service.1"'],
    ['second', '"service.2"'],
  ])
})

it('keeps the catalog separate, then creates an image with auth/tenant headers and opens Overview', async () => {
  await act(async () => {
    render()
  })
  expect(container.querySelector('form:not(.inventory-search)')).toBeNull()
  await fillCreateForm()
  await submit()
  const [, request] = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')!
  expect(request!.headers).toMatchObject({
    Authorization: 'Bearer test-token',
    'X-Pole-Tenant-ID': 'alpha',
  })
  expect(JSON.parse(request!.body as string)).toMatchObject({
    name: 'sample',
    resourceGroup: group.name,
    exposure: 'Private',
    placement: { isolationScope: 'default', computeProfile: 'small' },
    replicas: 1,
  })
  expect(window.location.pathname).toBe('/web-services/service')
  expect(visibleText()).toContain('Running now')
  expect(container.textContent).toContain('sample is created and starts now.')
  await click('Configuration')
  expect(visibleText()).toContain('Compute profile')
})

it('creates no service while new applications are paused', async () => {
  paused = true
  await act(async () => {
    render()
  })
  await click('New service')
  await vi.waitFor(() => expect(visibleText()).toContain('New applications are paused'))
  expect(setting('Name').matches(':disabled')).toBe(true)
  await submit()
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  paused = false
  await click('Check again')
  await vi.waitFor(() => expect(visibleText()).not.toContain('New applications are paused'))
  expect(setting('Name').matches(':disabled')).toBe(false)
  await fillForm()
  await submit()
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(true)
})

it('preserves a rejected creation draft and its concrete API failure', async () => {
  failCreate = true
  await act(async () => {
    render()
  })
  await fillCreateForm()
  await submit()
  expect(container.querySelector('[role="alert"]')?.textContent).toContain(
    'This name already exists.',
  )
  expect(setting('Name').value).toBe('sample')
  expect(container.textContent).not.toContain('is created')
})

it('keeps a draft while the user looks at another section', async () => {
  await openService()
  await fill(setting('Tag'), 'draft')
  await click('Overview')
  expect(visibleText()).toContain('Running now')
  expect(configurationIsDirty()).toBe(true)
  await click('Configuration')
  expect(setting('Tag').value).toBe('draft')
  expect(puts()).toHaveLength(0)
})

it('leaves a creation draft only after confirmation', async () => {
  await openList()
  await fillCreateForm()
  await click('Web services')
  expect(container.querySelector('dialog')?.textContent).toContain('Discard unsaved changes?')
  await click('Cancel')
  expect(setting('Name').value).toBe('sample')
  await click('Web services')
  await click('Discard and continue')
  expect(container.querySelector('form:not(.inventory-search)')).toBeNull()
  expect(window.location.pathname).toBe('/web-services')
})

it('guards module navigation, tenant selection and browser unload without persisting form values', async () => {
  await act(async () => {
    render()
  })
  await fillCreateForm()
  await click('Resource groups')
  expect(container.querySelector('dialog')?.textContent).toContain('Discard unsaved changes?')
  await click('Cancel')
  await chooseTenantInMenu(container, 'beta')
  expect(selectTenant).not.toHaveBeenCalled()
  await click('Cancel')
  const unload = new Event('beforeunload', { cancelable: true })
  window.dispatchEvent(unload)
  expect(unload.defaultPrevented).toBe(true)
  expect(JSON.stringify({ ...localStorage })).not.toMatch(/test-token|sample/)
  await click('Resource groups')
  await click('Discard and continue')
  expect(container.textContent).toContain('Group provider')
})

it('saves configuration, clears the dirty guard and restores only server data after remount', async () => {
  created = true
  await openService()
  await fill(setting('Tag'), 'saved-tag')
  await submit()
  const [, request] = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')!
  expect(request!.headers).toMatchObject({
    Authorization: 'Bearer test-token',
    'X-Pole-Tenant-ID': 'alpha',
  })
  expect(configurationIsDirty()).toBe(false)
  const unload = new Event('beforeunload', { cancelable: true })
  window.dispatchEvent(unload)
  expect(unload.defaultPrevented).toBe(false)
  await act(async () => {
    root.unmount()
  })
  root = createRoot(container)
  await act(async () => {
    render()
  })
  expect(setting('Tag').value).toBe('saved-tag')
})

it('drops a pending navigation confirmation when an external session change removes its draft', async () => {
  await act(async () => {
    render()
  })
  await fillCreateForm()
  await click('Resource groups')
  expect(container.querySelector('dialog')).not.toBeNull()
  await act(async () => {
    render('alpha', 'Owner', 'other-user')
  })
  await act(async () => {
    render()
  })
  expect(container.querySelector('dialog')).toBeNull()
  await fill(setting('Name'), 'fresh-draft')
  expect(container.querySelector('dialog')).toBeNull()
})

it('keeps an update draft dirty when the server rejects it', async () => {
  created = true
  failUpdate = true
  await openService()
  await fill(setting('Tag'), 'rejected-tag')
  await submit()
  expect(container.querySelector('[role="alert"]')?.textContent).toContain('Configuration changed.')
  expect(setting('Tag').value).toBe('rejected-tag')
  expect(configurationIsDirty()).toBe(true)
})

it('follows the server until the reader changes a setting, and then asks which value to keep', async () => {
  created = true
  await openService()
  const serverHas = async (activeRevision: number, tag: string) => {
    records.set(service.id, {
      ...service,
      activeRevision,
      configurationRevision: activeRevision,
      spec: { ...service.spec, image: { ...service.spec.image!, tag } },
    })
    await reread()
  }
  await serverHas(2, 'server-two')
  expect(setting('Tag').value).toBe('server-two')
  expect(configurationIsDirty()).toBe(false)

  await fill(setting('Tag'), 'mine')
  await serverHas(3, 'server-three')
  expect(setting('Tag').value).toBe('mine')
  expect(visibleText()).toContain('Somebody changed this to “server-three” while you edited it.')
  await submit()
  expect(puts()).toHaveLength(0)

  await click('Use the new value')
  expect(setting('Tag').value).toBe('server-three')
  expect(configurationIsDirty()).toBe(false)

  await fill(setting('Tag'), 'mine')
  await serverHas(4, 'server-four')
  await click('Keep mine')
  await submit()
  expect(seenBy(puts()[0][1])).toBe('"service.4"')
  expect(records.get(service.id)?.spec.image?.tag).toBe('mine')
  expect(configurationIsDirty()).toBe(false)
})

it('keeps a newer image and saves only the setting that the reader changed', async () => {
  created = true
  await openService()
  await fill(setting('Instances'), '2')
  // Somebody chooses another image after the page was read, so the first save is refused.
  const newer = { ...service.spec, image: { ...service.spec.image!, tag: 'newer' } }
  records.set(service.id, { ...service, activeRevision: 2, configurationRevision: 2, spec: newer })
  await submit()
  // The page has read the new image, and nothing that the reader edited changed there.
  expect(setting('Tag').value).toBe('newer')
  expect(setting('Instances').value).toBe('2')
  expect(visibleText()).not.toContain('Somebody changed')
  await submit()
  const [refused, saved] = puts().map(([, init]) => init!)
  expect([refused, saved].map(seenBy)).toEqual(['"service.1"', '"service.2"'])
  expect(JSON.parse(saved.body as string)).toMatchObject({ replicas: 2, spec: written(newer) })
})

it('says that a service does not exist without opening a form', async () => {
  await openService('configuration', 'missing')
  expect(visibleText()).toContain('This web service was not found')
  expect(container.querySelector('form:not(.inventory-search)')).toBeNull()
  const [, request] = fetchMock.mock.calls.find(([url]) =>
    String(url).endsWith('/web-services/missing'),
  )!
  expect(request!.headers).toMatchObject({
    Authorization: 'Bearer test-token',
    'X-Pole-Tenant-ID': 'alpha',
  })
})

it.each([
  ['Active', 'Owner', true],
  ['Deleting', 'Owner', true],
  ['Deleting', 'Viewer', false],
] as const)(
  'for a web service that is %s, offers a retry to an %s: %s',
  async (lifecycle, role, offered) => {
    created = true
    const placement = {
      ...service.placement!,
      status: 'DeleteFailed',
      desiredOperation: 'Delete' as const,
      failureCode: 'TargetUnavailable',
      failedAttempts: 1,
      retryable: true,
      retryNotBeforeUtc: '2026-12-24T10:00:00Z',
    }
    records.set(service.id, { ...service, lifecycle, placement })
    const baseline = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation((input, init) => {
      if (!new URL(String(input), 'http://localhost').pathname.endsWith('/operations'))
        return baseline(input, init)
      return json({
        ...page([
          {
            deployment: {
              id: placement.deploymentId,
              resourceType: 'pole/web-service',
              resourceId: service.id,
              placement,
            },
            phase: 'Failed',
            retryable: true,
            sinceUtc: '2026-01-01T00:00:00Z',
            attemptCount: 1,
          },
        ]),
        checkedAtUtc: new Date().toISOString(),
        counts: { waiting: 0, accepted: 0, running: 0, applied: 0, retrying: 1, failed: 0 },
      })
    })
    await act(async () => render('alpha', role))
    await click('sample')
    expect(visibleText()).toContain('TargetUnavailable')
    expect(visibleText().includes('Retry now')).toBe(offered)
    await click('Logs')
    expect(visibleText()).toContain('No instance runs now.')
    // The notice above the sections offers the retry, so Logs does not repeat it.
    expect(visibleText().includes('Retry now')).toBe(offered)
    expect(container.textContent).not.toContain('Retry this delete')
  },
)

it('allows a viewer to inspect each section without showing mutation forms', async () => {
  created = true
  await act(async () => {
    render('alpha', 'Viewer')
  })
  expect(button('New service')).toBeUndefined()
  await click('sample')
  expect(button('More actions')).toBeUndefined()
  await click('Configuration')
  expect(visibleText()).toContain('Your access does not allow changing these settings.')
  expect([...container.querySelectorAll('.settings :is(input, select, textarea)')]).toEqual([])
  expect(visibleText()).toContain('Compute profile')
  expect(visibleText()).not.toContain('Retry now')
})

it('does not announce a creation that completes after the tenant changed', async () => {
  let resolveCreate!: (response: Response) => void
  pendingCreate = new Promise<Response>((resolve) => {
    resolveCreate = resolve
  })
  await act(async () => {
    render()
  })
  await fillCreateForm()
  await submit()
  await chooseTenant('beta')
  await act(async () => {
    resolveCreate(new Response(JSON.stringify({ id: service.id })))
  })
  expect(container.textContent).not.toContain('is created')
  expect(window.location.pathname).toBe('/web-services')
  expect(container.querySelector('form:not(.inventory-search)')).toBeNull()
})

const authoringPlan = {
  candidateKey: 'docker',
  kind: 'Dockerfile',
  displayName: 'Dockerfile',
  manifestPath: 'Dockerfile',
  sourceRoot: '.',
  confidence: 'High',
  signals: [],
  warnings: [],
  commands: [],
  dockerfilePreview: 'FROM scratch',
}
const gitSource = {
  id: 'source',
  technicalName: 'application',
  revision: 1,
  connectionId: 'connection',
  externalRepositoryId: 'repository',
  repositoryFullName: 'team/app',
  repositoryUrl: 'https://github.com/team/app',
  isPrivate: true,
  branch: 'main',
}
const buildConfiguration = {
  id: 'configuration',
  technicalName: 'app-build',
  revision: 1,
  webServiceId: service.id,
  sourceRepositoryId: gitSource.id,
  recipe: { dockerfile: 'FROM scratch' },
}
const gitAccount = { id: 'connection', accountLogin: 'team' }
/** The answers that a choice of the connected repository needs, or nothing for another request. */
const gitChoices = (path: string, sources: object[] = [gitSource]) => {
  if (path.endsWith('/git-provider-connections')) return json([gitAccount])
  if (path.endsWith('/source-repositories')) return json(sources)
  if (path.endsWith('/repositories'))
    return json({
      items: [{ id: 'repository', fullName: 'team/app', defaultBranch: 'main' }],
      hasMore: false,
    })
  if (path.endsWith('/branches')) return json({ items: [{ name: 'main' }], hasMore: false })
  if (path.endsWith('/analysis'))
    return json({ branch: 'main', commitSha: 'abc123456789', candidates: [authoringPlan] })
}
async function chooseGitSource() {
  await chooseMode('Git repository')
  await fill(setting('Repository'), 'repository')
  await settle()
  await openMoreSettings()
  await fill(setting('Build configuration technical name'), 'app-build')
}
async function chooseMode(title: string) {
  await act(async () =>
    [...container.querySelectorAll('.choice-card')]
      .find((card) => card.querySelector('strong')?.textContent === title)!
      .querySelector('input')!
      .click(),
  )
  await settle()
}
it('recovers accepted source configuration after a lost response without creating another service or configuration', async () => {
  const base = fetchMock.getMockImplementation()!
  let configurationAccepted = false
  fetchMock.mockImplementation((url, init) => {
    const path = new URL(String(url), 'http://localhost').pathname
    const choice = gitChoices(path)
    if (choice) return choice
    if (path.endsWith('/source-build-configurations')) {
      if (init?.method === 'POST') {
        configurationAccepted = true
        return Promise.resolve(
          new Response('Connection lost after configuration acceptance.', { status: 503 }),
        )
      }
      return json(configurationAccepted ? [buildConfiguration] : [])
    }
    if (path.endsWith('/builds') && init?.method === 'POST')
      return json({
        id: 'build',
        configurationId: 'configuration',
        webServiceId: service.id,
        resourceGroupId: 'group',
        branch: 'main',
        commitSha: 'abc123456789',
        createdAtUtc: '2026-10-03T00:00:00Z',
        state: { status: 'queued' },
      })
    return base(url, init)
  })
  await act(async () => render())
  await fillCreateForm()
  await chooseGitSource()
  await submit()
  expect(container.textContent).toContain('sample is created')
  expect(container.textContent).toContain('Connection lost after configuration acceptance.')
  await click('Try again')
  expect(window.location.pathname).toMatch(/^\/web-services\/service\/deployments/)
  expect(
    fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/web-services') && init?.method === 'POST',
    ),
  ).toHaveLength(1)
  expect(
    fetchMock.mock.calls.filter(
      ([url, init]) =>
        String(url).endsWith('/source-build-configurations') && init?.method === 'POST',
    ),
  ).toHaveLength(1)
  expect(
    fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/builds') && init?.method === 'POST',
    ),
  ).toHaveLength(1)
})
it('does not continue a multi-step Git mutation after the originating tenant workspace is unmounted', async () => {
  const base = fetchMock.getMockImplementation()!
  let resolveConfigurations!: (value: Response) => void
  const pending = new Promise<Response>((resolve) => {
    resolveConfigurations = resolve
  })
  fetchMock.mockImplementation((url, init) => {
    const path = new URL(String(url), 'http://localhost').pathname
    const choice = gitChoices(path)
    if (choice) return choice
    // The first read is before the service exists, the held one after.
    if (path.endsWith('/source-build-configurations') && !init?.method && created) return pending
    return base(url, init)
  })
  await act(async () => render())
  await fillCreateForm()
  await chooseGitSource()
  await submit()
  expect(created).toBe(true)
  expect(button('Creating…').disabled).toBe(true)
  await chooseTenant('beta')
  await act(async () =>
    resolveConfigurations(new Response('[]', { headers: { 'Content-Type': 'application/json' } })),
  )
  expect(
    fetchMock.mock.calls.some(
      ([url, init]) =>
        String(url).endsWith('/source-build-configurations') && init?.method === 'POST',
    ),
  ).toBe(false)
  expect(
    fetchMock.mock.calls.some(
      ([url, init]) => String(url).endsWith('/builds') && init?.method === 'POST',
    ),
  ).toBe(false)
  expect(container.textContent).not.toContain('is created')
})
it('keeps the image while the user looks at the other source', async () => {
  const base = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation(
    (url, init) => gitChoices(new URL(String(url), 'http://localhost').pathname) ?? base(url, init),
  )
  await act(async () => render())
  await fillCreateForm()
  await chooseMode('Git repository')
  expect(setting('Name').value).toBe('sample')
  await submit()
  expect(container.textContent).toContain('Select a repository.')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  await chooseMode('Container image')
  expect(setting('Image').value).toBe('library/nginx')
  expect(button('Create service').disabled).toBe(false)
})

it('offers Git creation only with source-builds.write as well as web-services.write', async () => {
  const owner = accessFor('alpha', 'Owner')
  overrideTenantAccess('alpha', {
    ...owner,
    resourceGroups: {
      ...owner.resourceGroups,
      all: owner.resourceGroups.all.filter((id) => !id.startsWith('pole/source-builds.')),
    },
  })
  try {
    await act(async () => render())
    await fillCreateForm()
    expect(container.querySelector('[aria-label="Where the code comes from"]')).toBeNull()
    expect(button('Create service').disabled).toBe(false)
  } finally {
    overrideTenantAccess('alpha')
  }
})

it('preserves a dirty configuration and selected tab across token rotation, then uses the current credential', async () => {
  created = true
  await openService()
  await fill(setting('Tag'), 'token-refresh-draft')
  const url = window.location.href
  await act(async () => render('alpha', 'Owner', 'user', 'refreshed-token'))
  expect(setting('Tag').value).toBe('token-refresh-draft')
  expect(window.location.href).toBe(url)
  expect(container.querySelector('dialog')).toBeNull()
  await reread()
  expect(setting('Tag').value).toBe('token-refresh-draft')
  expect(
    fetchMock.mock.calls
      .filter(([url]) => String(url).endsWith('/web-services/service'))
      .at(-1)?.[1]?.headers,
  ).toMatchObject({ Authorization: 'Bearer refreshed-token', 'X-Pole-Tenant-ID': 'alpha' })
  await submit()
  expect(
    fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')?.[1]?.headers,
  ).toMatchObject({ Authorization: 'Bearer refreshed-token' })
})

it('retains the accepted draft and blocks another write until a post-save read recovers', async () => {
  created = true
  await openService()
  await fill(setting('Tag'), 'accepted-tag')
  const base = fetchMock.getMockImplementation()!
  let unavailable = true
  fetchMock.mockImplementation((url, init) =>
    String(url).endsWith('/web-services/service') && !init?.method && unavailable
      ? Promise.resolve(new Response('Read temporarily unavailable', { status: 503 }))
      : base(url, init),
  )
  await submit()
  expect(setting('Tag').value).toBe('accepted-tag')
  expect(setting('Tag').matches(':disabled')).toBe(true)
  expect(configurationIsDirty()).toBe(false)
  expect(container.textContent).toContain('The changes are saved.')
  expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')).toHaveLength(1)
  unavailable = false
  await reread()
  expect(setting('Tag').value).toBe('accepted-tag')
  expect(container.textContent).not.toContain('The changes are saved.')
  await fill(setting('Tag'), 'next-tag')
  await submit()
  const writes = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
  expect(seenBy(writes.at(-1)![1])).toBe('"service.2"')
})

it('reads the accepted revision instead of adopting a pre-save response that finishes late', async () => {
  created = true
  await openService()
  await fill(setting('Tag'), 'accepted-tag')
  const base = fetchMock.getMockImplementation()!
  let complete!: (value: Response) => void
  const oldRead = new Promise<Response>((resolve) => {
    complete = resolve
  })
  let intercept = true
  let signal: AbortSignal | null | undefined
  fetchMock.mockImplementation((url, init) => {
    if (String(url).endsWith('/web-services/service') && !init?.method && intercept) {
      intercept = false
      signal = init?.signal
      return oldRead
    }
    return base(url, init)
  })
  // The answer comes later, so nothing waits for it here.
  await startReread()
  await submit()
  expect(signal?.aborted).toBe(true)
  await act(async () => complete(await json(service)))
  expect(setting('Tag').value).toBe('accepted-tag')
  await fill(setting('Tag'), 'next-tag')
  await submit()
  const writes = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
  expect(seenBy(writes.at(-1)![1])).toBe('"service.2"')
})

it('clears the discarded editor guard and disables mutations when membership becomes Viewer', async () => {
  created = true
  await openService()
  await fill(setting('Tag'), 'privileged-draft')
  await act(async () => render('alpha', 'Viewer'))
  expect(container.textContent).toContain('Your access does not allow changing these settings.')
  expect(button('Save and roll out')).toBeUndefined()
  expect(configurationIsDirty()).toBe(false)
  await click('Resource groups')
  expect(container.querySelector('dialog')).toBeNull()
  expect(container.textContent).toContain('Group provider')
})

it('freezes the selected Git source and delivery mode while the initial create request is pending', async () => {
  const base = fetchMock.getMockImplementation()!
  let resolveCreate!: (response: Response) => void
  pendingCreate = new Promise<Response>((resolve) => {
    resolveCreate = resolve
  })
  fetchMock.mockImplementation((url, init) => {
    const path = new URL(String(url), 'http://localhost').pathname
    const choice = gitChoices(path)
    if (choice) return choice
    if (path.endsWith('/source-build-configurations') && init?.method === 'POST')
      return json(buildConfiguration)
    if (path.endsWith('/builds') && init?.method === 'POST')
      return json({ id: 'build', configurationId: 'configuration', webServiceId: service.id })
    return base(url, init)
  })
  await act(async () => render())
  await fillCreateForm()
  await chooseGitSource()
  await submit()
  expect(container.querySelector('.choice-card input')!.matches(':disabled')).toBe(true)
  expect(setting('Repository').matches(':disabled')).toBe(true)
  expect(setting('Repository').value).toBe('repository')
  await act(async () => resolveCreate(new Response(JSON.stringify({ id: service.id }))))
  const write = fetchMock.mock.calls.find(
    ([url, init]) =>
      String(url).endsWith('/source-build-configurations') && init?.method === 'POST',
  )!
  expect(JSON.parse(String(write[1]?.body))).toEqual({
    sourceRepositoryId: 'source',
    webServiceId: service.id,
    technicalName: 'app-build',
    recipe: { dockerfile: 'FROM scratch' },
  })
  const create = fetchMock.mock.calls.find(
    ([url, init]) => String(url).endsWith('/web-services') && init?.method === 'POST',
  )!
  const body = JSON.parse(String(create[1]?.body))
  expect(body.creationMode).toBe('SourceBuild')
  expect(body.spec.image).toBeNull()
  expect(window.location.pathname).toMatch(/^\/web-services\/service\/deployments/)
})

it('recovers an accepted build queue response without queueing the job twice', async () => {
  const base = fetchMock.getMockImplementation()!
  let queued = false
  const job = {
    id: 'build',
    configurationId: 'configuration',
    webServiceId: service.id,
    resourceGroupId: 'group',
    branch: 'main',
    commitSha: 'abc',
    createdAtUtc: '2026-10-03T00:00:00Z',
    state: { status: 'queued' },
  }
  fetchMock.mockImplementation((url, init) => {
    const path = new URL(String(url), 'http://localhost').pathname
    const choice = gitChoices(path)
    if (choice) return choice
    if (path.endsWith('/source-build-configurations'))
      return json(init?.method === 'POST' ? buildConfiguration : queued ? [buildConfiguration] : [])
    if (path.endsWith('/source-build-jobs')) return json(page(queued ? [job] : []))
    if (path.endsWith('/builds') && init?.method === 'POST') {
      queued = true
      return Promise.resolve(new Response('Queue result unavailable', { status: 503 }))
    }
    return base(url, init)
  })
  await act(async () => render())
  await fillCreateForm()
  await chooseGitSource()
  await submit()
  expect(container.textContent).toContain('sample is created')
  await click('Try again')
  expect(window.location.pathname).toMatch(/^\/web-services\/service\/deployments/)
  expect(
    fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/builds') && init?.method === 'POST',
    ),
  ).toHaveLength(1)
})

it('retains the creation draft after a definitive rejection and never repeats an uncertain create', async () => {
  await act(async () => render())
  await fillCreateForm()
  failCreate = true
  await submit()
  expect(setting('Name').value).toBe('sample')
  expect(setting('Image').value).toBe('library/nginx')
  const base = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((url, init) =>
    String(url).endsWith('/web-services') && init?.method === 'POST'
      ? Promise.resolve(new Response('Creation result unavailable', { status: 503 }))
      : base(url, init),
  )
  await submit()
  expect(container.textContent).toContain('The request is not repeated.')
  await click('Look for the service')
  expect(container.textContent).toContain('The creation result is still unknown.')
  expect(
    fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/web-services') && init?.method === 'POST',
    ),
  ).toHaveLength(2)
})

const scaleForm = async () => {
  created = true
  const baseline = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) =>
    new URL(String(input), 'http://localhost').pathname.endsWith('/compute-profiles/available')
      ? json([
          {
            id: 'small',
            technicalName: 'small',
            displayName: 'Small',
            isDefault: true,
            resources: { requests: { cpuMillis: 100, memoryMi: 128 } },
          },
          {
            id: 'large',
            technicalName: 'large-profile',
            displayName: 'Large',
            isDefault: false,
            resources: { requests: { cpuMillis: 500, memoryMi: 512 } },
          },
        ])
      : baseline(input, init),
  )
  await openService()
}
/** The specification as a write sends it: without what only a read has. */
const written = (spec: WebService['spec']) => {
  const { imageAuthority, ...sent } = spec
  void imageAuthority
  return {
    ...sent,
    config: {
      connectionEnvironmentReferences: {},
      secretEnvironmentReferences: {},
      ...spec.config,
    },
  }
}
const puts = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')

it('saves replicas and the compute profile together, only with the button', async () => {
  await scaleForm()
  expect(button('Save and roll out')).toBeUndefined()

  await fill(setting('Instances'), '3')
  await fill(setting('Compute profile'), 'large')
  expect(puts()).toHaveLength(0)
  await click('Save and roll out')

  expect(puts()).toHaveLength(1)
  expect(JSON.parse(puts()[0][1]!.body as string)).toEqual({
    spec: written(service.spec),
    exposure: 'Private',
    tags: [],
    replicas: 3,
    placement: { computeProfile: 'large-profile' },
  })
  expect(seenBy(puts()[0][1])).toBe('"service.1"')
  expect(container.textContent).toContain('The changes of sample are saved and roll out now.')
})

it('keeps the current compute profile when only the replicas change', async () => {
  await scaleForm()
  await fill(setting('Instances'), '2')
  await click('Save and roll out')
  const body = JSON.parse(puts()[0][1]!.body as string)
  expect(body.replicas).toBe(2)
  expect(body).not.toHaveProperty('placement')
})

it('does not save a compute profile that is no longer offered', async () => {
  await scaleForm()
  await fill(setting('Compute profile'), 'large')
  const base = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) =>
    String(input).includes('/compute-profiles/available') ? json([]) : base(input, init),
  )
  await reread()
  await click('Save and roll out')
  expect(visibleText()).toContain('This profile is not available any more. Select another one.')
  expect(puts()).toHaveLength(0)
})

it.each(['', '0', '1001', '1.5'])('does not send %j replicas', async (replicas) => {
  await scaleForm()
  await fill(setting('Instances'), replicas)
  await click('Save and roll out')
  expect(puts()).toHaveLength(0)
  expect(visibleText()).toContain('Use a whole number from 1 to 1000.')
})

it('keeps the scale draft when the server rejects it', async () => {
  failUpdate = true
  await scaleForm()
  await fill(setting('Instances'), '4')
  await click('Save and roll out')
  expect(visibleText()).toContain('Configuration changed. Refresh and retry.')
  expect(setting('Instances').value).toBe('4')
  expect(button('Save and roll out').disabled).toBe(false)
})

it('sends the current replicas with a configuration change', async () => {
  records.set(service.id, {
    ...service,
    placement: { ...service.placement!, fixedReplicas: 5 },
  })
  created = true
  await openService()
  await click('Add variable')
  await fill(container.querySelector('[aria-label="Name of the new variable"]')!, 'FEATURE')
  await fill(container.querySelector('[aria-label="Value of FEATURE"]')!, 'enabled')
  await click('Save and roll out')
  const body = JSON.parse(puts()[0][1]!.body as string)
  expect(body.replicas).toBe(5)
  expect(body.spec.config.environmentVariables).toEqual({ FEATURE: 'enabled' })
  expect(body).not.toHaveProperty('placement')
})

describe('a service that was made through the API', () => {
  const probe = (path: string, port: string, initialDelaySeconds: number) => ({
    http: { path, port },
    initialDelaySeconds,
    periodSeconds: 20,
    timeoutSeconds: 2,
    failureThreshold: 6,
    successThreshold: 1,
  })
  const spec: WebService['spec'] = {
    ...service.spec,
    config: {
      environmentVariables: { GREETING: '  hello  ', CERTIFICATE: 'first line\nsecond line' },
      portMappings: [
        { servicePort: 80, targetPort: '8080', protocol: 'TCP', name: 'web' },
        { servicePort: 5353, targetPort: '5353', protocol: 'UDP', name: 'names' },
      ],
    },
    probes: {
      startup: probe('/ready', '8080', 60),
      liveness: probe('/alive', '8081', 30),
      readiness: probe('/ready', '8080', 5),
    },
  }
  const saved = async () => {
    await submit()
    return JSON.parse(puts()[0][1]!.body as string).spec as WebService['spec']
  }
  const openAdvanced = () =>
    act(async () => container.querySelector<HTMLElement>('.settings__advanced summary')!.click())
  beforeEach(async () => {
    created = true
    records.set(service.id, { ...service, spec })
    await openService()
  })

  it('keeps what the form does not show when another field changes', async () => {
    await fill(setting('Tag'), 'new-tag')
    const after = await saved()
    expect(after.image!.tag).toBe('new-tag')
    expect({ ...after, image: null }).toEqual({ ...written(spec), image: null })
  })

  it('names what the variables use and keeps a hidden connection without its name', async () => {
    const connectionEnvironmentReferences = {
      SEEN: { connectionId: 'a', connection: 'sample-orders', valueKind: 'Host' as const },
      HIDDEN: { connectionId: 'b', connection: null, valueKind: 'Port' as const },
    }
    const config = {
      ...spec.config,
      connectionEnvironmentReferences,
      secretEnvironmentReferences: { TOKEN: { secretId: 'c', secret: 'shop-key', key: 'token' } },
    }
    records.set(service.id, { ...service, spec: { ...spec, config } })
    await reread()
    await fill(setting('Tag'), 'new-tag')
    const after = (await saved()).config
    expect(after.connectionEnvironmentReferences).toEqual({
      SEEN: { connection: 'sample-orders', valueKind: 'Host', configurationKey: null },
      HIDDEN: { connection: null, valueKind: 'Port', configurationKey: null },
    })
    expect(after.secretEnvironmentReferences).toEqual({
      TOKEN: { secret: 'shop-key', key: 'token' },
    })
  })

  it('sends no image for a service that a build delivers', async () => {
    const imageAuthority = {
      mode: 'DeliveredSourceBuild' as const,
      configurationId: 'configuration',
      jobId: 'build',
      generation: 1,
      digest: null,
    }
    records.set(service.id, { ...service, spec: { ...spec, imageAuthority } })
    await reread()
    await fill(setting('Instances'), '2')
    const after = await saved()
    expect(after.image).toBeNull()
    expect(after).not.toHaveProperty('imageAuthority')
  })

  it('changes only the edited check and keeps its times', async () => {
    await openAdvanced()
    await fill(setting('Readiness check path'), '/up')
    const { probes } = await saved()
    expect(probes).toEqual({
      startup: probe('/ready', '8080', 60),
      liveness: probe('/alive', '8081', 30),
      readiness: probe('/up', '8080', 5),
    })
  })

  it('does not copy a command that a field cannot show to the other checks', async () => {
    const script = {
      ...probe('/ready', '8080', 5),
      http: undefined,
      command: ['sh', '-c', 'if true\nthen exit 0\nfi'],
    }
    const probes = { ...spec.probes, readiness: script }
    records.set(service.id, { ...service, activeRevision: 2, spec: { ...spec, probes } })
    await reread()
    await openAdvanced()
    const separate = [...container.querySelectorAll('label')]
      .find((label) => label.textContent!.includes('Different checks'))!
      .querySelector('input')!
    expect([separate.checked, separate.disabled]).toEqual([true, true])
    expect(visibleText()).toContain('The readiness command cannot be used for all checks here')
    await fill(setting('Tag'), 'new-tag')
    expect((await saved()).probes).toEqual(probes)
  })

  it('shows a command that a field cannot show as text of the API', async () => {
    const start = { command: ['sh', '-c', 'first\nsecond'], args: ['work'], userId: 1000 }
    records.set(service.id, { ...service, activeRevision: 2, spec: { ...spec, ...start } })
    await reread()
    await openAdvanced()
    expect(visibleText()).toContain('a value is empty or has several lines.')
    await fill(setting('Tag'), 'new-tag')
    expect(await saved()).toMatchObject(start)
  })

  it('keeps the question about a command that somebody replaced by one with several lines', async () => {
    const script = ['sh', '-c', 'first\nsecond']
    const check = { ...probe('/ready', '8080', 5), http: undefined, command: ['check'] }
    const checks = { startup: check, liveness: check, readiness: check }
    const start = { command: ['node'], args: ['work'], userId: null }
    const serverHas = async (activeRevision: number, change: Partial<WebService['spec']>) => {
      records.set(service.id, {
        ...service,
        activeRevision,
        configurationRevision: activeRevision,
        spec: { ...spec, ...start, probes: checks, ...change },
      })
      await reread()
    }
    const fields = () => [...container.querySelectorAll('textarea')].filter(visible)
    await serverHas(2, {})
    await openAdvanced()
    await fill(
      fields().find((field) => field.value === 'node')!,
      'mine',
    )
    await serverHas(3, { command: script })
    expect(fields().map((field) => field.value)).toContain('mine')
    await click('Use the new value')
    expect(fields().map((field) => field.value)).not.toContain('mine')
    expect(visibleText()).toContain('a value is empty or has several lines.')

    await fill(
      fields().find((field) => field.value === 'check')!,
      'my-check',
    )
    const other = { ...check, command: script }
    await serverHas(4, { probes: { startup: other, liveness: other, readiness: other } })
    expect(fields().map((field) => field.value)).toContain('my-check')
    await click('Keep mine')
    const { probes } = await saved()
    expect(probes.readiness?.command).toEqual(['my-check'])
  })

  it('gives no port to a service without one', async () => {
    const config = { ...spec.config, portMappings: [] }
    records.set(service.id, { ...service, activeRevision: 2, spec: { ...spec, config } })
    await reread()
    await fill(setting('Tag'), 'new-tag')
    expect((await saved()).config.portMappings).toEqual([])
  })

  it('changes only the port of the web traffic', async () => {
    await fill(setting('Application port'), '3000')
    const { config } = await saved()
    expect(config.portMappings).toEqual([
      { servicePort: 80, targetPort: '3000', protocol: 'TCP', name: 'web' },
      spec.config.portMappings[1],
    ])
  })
})

describe('the metrics of the application', () => {
  const warning = 'Anyone on the internet can read these metrics.'

  it('are saved with the port and the usual path', async () => {
    created = true
    await openService()
    await fill(setting('Metrics port'), '9100')
    await click('Save and roll out')
    expect(JSON.parse(puts()[0][1]!.body as string).spec.metrics).toEqual({
      port: 9100,
      path: '/metrics',
    })
  })

  it('come with a warning only on the port that everyone can open', async () => {
    created = true
    await openService()
    await fill(setting('Application port'), '8080')
    await fill(setting('Metrics port'), '8080')
    expect(visibleText()).not.toContain(warning)
    await fill(setting('Who can open it'), 'Public')
    expect(visibleText()).toContain(warning)
    await fill(setting('Metrics port'), '9100')
    expect(visibleText()).not.toContain(warning)
  })
})

it('refreshes a mounted service and catalog after an accepted operational retry', async () => {
  created = true
  let retried = false
  records.set(service.id, {
    ...service,
    placement: {
      ...service.placement!,
      status: 'Failed',
      failureCode: 'TargetUnavailable',
      failedAttempts: 1,
      retryable: true,
    },
  })
  const baseline = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((input, init) => {
    const path = new URL(String(input), 'http://localhost').pathname
    if (path.endsWith('/resource-deployments/operations')) {
      const placement = records.get(service.id)!.placement!
      return json({
        ...page([
          {
            deployment: {
              id: placement.deploymentId,
              resourceType: 'pole/web-service',
              resourceId: service.id,
              placement,
            },
            phase: retried ? 'Accepted' : 'Failed',
            retryable: true,
            sinceUtc: '2026-01-01T00:00:00Z',
            attemptCount: 1,
          },
        ]),
        checkedAtUtc: new Date().toISOString(),
        counts: {
          waiting: 0,
          accepted: retried ? 1 : 0,
          running: 0,
          applied: 0,
          retrying: retried ? 0 : 1,
          failed: 0,
        },
      })
    }
    if (path.endsWith('/resource-deployments/deployment/retry')) {
      retried = true
      records.set(service.id, {
        ...service,
        placement: {
          ...service.placement!,
          status: 'Pending',
          deploymentRevision: 2,
          failedAttempts: 1,
        },
      })
      return json({ id: 'deployment' }, 202)
    }
    return baseline(input, init)
  })
  await openService()
  await click('Retry now')
  expect(visibleText()).toContain('The next attempt is in progress.')
  expect(
    fetchMock.mock.calls.some(
      ([input, init]) =>
        String(input).includes('/resource-deployments/deployment/retry') && init?.method === 'POST',
    ),
  ).toBe(true)
})

it('keeps Git-owned configuration read-only with source and blocker information', async () => {
  records.set(service.id, {
    ...service,
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://github.com/lsbV/example',
      blocker: 'SecretValuesMissing',
      pendingRemoval: false,
      configurationApplied: false,
    },
  })
  created = true
  window.history.replaceState({}, '', `/web-services/${service.id}/configuration`)
  await act(async () => render())
  expect(visibleText()).toContain('Git manages this configuration')
  expect(visibleText()).toContain('SecretValuesMissing')
  expect(button('Save and roll out')).toBeUndefined()
  expect([...container.querySelectorAll('.settings :is(input, select, textarea)')]).toEqual([])
  expect(visibleText()).toMatch(/Source\s+source/)
  expect(container.querySelector('a[href="https://github.com/lsbV/example"]')).toBeNull()
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
})

it('renders a configured service awaiting its first artifact without a placeholder image or active configuration actions', async () => {
  created = true
  records.set(service.id, {
    ...service,
    lifecycle: 'AwaitingFirstArtifact',
    spec: {
      ...service.spec,
      image: null,
      imageAuthority: {
        mode: 'PendingSourceBuild',
        configurationId: 'configuration',
        jobId: null,
        generation: null,
        digest: null,
      },
    },
  })
  await act(async () => render())
  await click('sample')
  expect(container.textContent).toContain('Waiting for its first build')
  expect(container.textContent).toContain('The service starts after its first successful build.')
  await click('Configuration')
  expect(textInput('nginxinc/nginx-unprivileged')).toBeUndefined()
})

it('allows manual Build for a Git-owned service awaiting an artifact while configuration writes remain disabled', async () => {
  created = true
  const gitOps = {
    sourceId: 'gitops-source',
    sourceUrl: 'https://github.com/team/configuration',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  records.set(service.id, {
    ...service,
    gitOps,
    lifecycle: 'AwaitingFirstArtifact',
    spec: {
      ...service.spec,
      image: null,
      imageAuthority: {
        mode: 'PendingSourceBuild',
        configurationId: 'configuration',
        jobId: null,
        generation: null,
        digest: null,
      },
    },
  })
  const base = fetchMock.getMockImplementation()!
  fetchMock.mockImplementation((url, init) => {
    const path = new URL(String(url), 'http://localhost').pathname
    if (path.endsWith('/source-build-configurations'))
      return json([{ ...buildConfiguration, gitOps }])
    const choice = gitChoices(path)
    if (choice) return choice
    return base(url, init)
  })
  await act(async () => render())
  await click('sample')
  await click('Configuration')
  expect(button('Deploy latest commit').disabled).toBe(false)
  expect(button('Remove build configuration')).toBeUndefined()
  expect([...container.querySelectorAll('.settings__form :is(input, select, textarea)')]).toEqual(
    [],
  )
})

it('shows by itself that an automatic retry succeeded', async () => {
  created = true
  const deployment = (changes: Partial<WebServiceDeployment>) =>
    records.set(service.id, { ...service, placement: { ...service.placement!, ...changes } })
  deployment({
    status: 'Failed',
    failureCode: 'TargetUnavailable',
    failedAttempts: 1,
    retryable: true,
  })
  vi.useFakeTimers()
  try {
    await act(async () => render())
    await click('sample')
    const status = () => container.querySelector('[data-testid="deployment-status"]')?.textContent
    expect(status()).toBe('Retrying')
    deployment({ status: 'Applied', observedGeneration: 1 })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000)
    })
    expect(status()).toBe('Deployed')
  } finally {
    vi.useRealTimers()
  }
})
