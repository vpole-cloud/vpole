// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../../test/inMenu'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { jsonResponse, strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { ActivityView } from './ActivityView'
import { auditPermissions } from './permissions'

const registry = createAppRegistry([
  {
    id: 'home',
    views: [
      {
        id: 'home',
        label: 'Home',
        path: '/home',
        navigation: inMenu,
        component: () => <p>Home</p>,
        access: 'tenant',
      },
    ],
    resourceTypes: [{ id: 'pole/web-service', label: 'Web service', viewId: 'home' }],
  },
  {
    id: 'audit',
    views: [
      {
        id: 'activity',
        label: 'Activity',
        path: '/activity',
        navigation: inMenu,
        component: ActivityView,
        access: 'tenant',
        available: ({ tenant }) => tenant.can(auditPermissions.tenantRead),
      },
    ],
  },
])

let root: Root
let container: HTMLDivElement
let denied: boolean
const requests = strictFetch()
const fetchMock = requests.fetch

beforeEach(() => {
  requests.reset()
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  window.history.replaceState(null, '', '/activity')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  denied = false
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname !== '/api/v1/audit-records') return requests.unhandled(input, init)
    if (denied) return Promise.resolve(new Response('{}', { status: 403 }))
    return jsonResponse({
      items: [
        {
          id: 'r1',
          actionId: 'pole/web-service.deletion-requested',
          occurredAtUtc: '2026-12-09T10:00:00Z',
          actor: {
            kind: 'Automation',
            sourceType: 'pole/gitops-source',
            sourceId: 'src-1',
            runId: 'run-1',
            requestedBy: null,
          },
          subjects: [
            { type: 'pole/web-service', id: 'gone', name: 'legacy', resourceGroupId: null },
          ],
          changes: [],
          visibility: 'ResourceReaders',
        },
      ],
      nextCursor: null,
    })
  })
  vi.stubGlobal('fetch', withTenantAccess(fetchMock))
})

afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
})

async function render(role: 'Owner' | 'Admin' | 'Member' | 'Viewer') {
  const tenant = { id: 'active', name: 'active', role, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'http://localhost', token: 'token' }}
        auth={{
          userId: 'user',
          isPlatformAdmin: false,
          logout: () => {},
        }}
        tenants={{
          items: [tenant],
          activeTenant: tenant,
          activeTenantId: 'active',
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
}
const navLabels = () =>
  [...container.querySelectorAll('nav[aria-label="Primary"] a')].map((link) => link.textContent)
const text = () => container.querySelector('#app-content')!.textContent!

it.each(['Owner', 'Admin'] as const)('shows tenant activity to %s', async (role) => {
  await render(role)
  expect(navLabels()).toContain('Activity')
  expect(text()).toContain('Deletion requested')
  expect(text()).toContain('GitOps source src-1')
  expect(text()).toContain('Web service legacy')
})

it.each(['Member', 'Viewer'] as const)('hides tenant activity from %s', async (role) => {
  await render(role)
  expect(navLabels()).not.toContain('Activity')
  expect(text()).not.toContain('Deletion requested')
  expect(text()).toContain('Your access does not include tenant activity.')
  expect(fetchMock).not.toHaveBeenCalled()
})

it('resets applied filters together with the form after a role change', async () => {
  await render('Admin')
  const select = container.querySelector<HTMLSelectElement>('form select')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value')!.set!.call(
      select,
      'System',
    )
    select.dispatchEvent(new Event('change', { bubbles: true }))
  })
  await act(async () =>
    container.querySelector<HTMLButtonElement>('form button[type="submit"]')!.click(),
  )
  expect(new URL(String(fetchMock.mock.calls.at(-1)![0])).searchParams.get('actorType')).toBe(
    'System',
  )

  await render('Owner')

  expect(container.querySelector<HTMLSelectElement>('form select')!.value).toBe('')
  expect(new URL(String(fetchMock.mock.calls.at(-1)![0])).searchParams.get('actorType')).toBeNull()
})

it('sends the applied filters as UTC query parameters', async () => {
  await render('Admin')
  const form = container.querySelector('form[aria-label="Activity filters"]')!
  const [from, to, actorType, actorId, subjectType] = [
    ...form.querySelectorAll('input, select'),
  ] as (HTMLInputElement | HTMLSelectElement)[]
  const set = (element: HTMLInputElement | HTMLSelectElement, value: string) => {
    const prototype =
      element instanceof HTMLSelectElement
        ? HTMLSelectElement.prototype
        : HTMLInputElement.prototype
    Object.getOwnPropertyDescriptor(prototype, 'value')!.set!.call(element, value)
    element.dispatchEvent(
      new Event(element instanceof HTMLSelectElement ? 'change' : 'input', { bubbles: true }),
    )
  }
  await act(async () => {
    set(from, '2026-12-01T00:00')
    set(to, '2026-12-02T00:00')
    set(actorType, 'User')
  })
  await act(async () => {
    set(actorId, 'user-7')
    set(subjectType, 'pole/web-service')
  })
  await act(async () => form.querySelector<HTMLButtonElement>('button[type="submit"]')!.click())

  const query = new URL(String(fetchMock.mock.calls.at(-1)![0])).searchParams
  expect(query.get('from')).toBe(new Date('2026-12-01T00:00').toISOString())
  expect(query.get('to')).toBe(new Date('2026-12-02T00:00').toISOString())
  expect(query.get('actorType')).toBe('User')
  expect(query.get('actorId')).toBe('user-7')
  expect(query.get('subjectType')).toBe('pole/web-service')
})

it('shows a refusal when the server denies the tenant view', async () => {
  denied = true
  await render('Owner')
  expect(text()).toContain('Activity unavailable')
  expect(text()).toContain('Your access does not include tenant activity.')
})
