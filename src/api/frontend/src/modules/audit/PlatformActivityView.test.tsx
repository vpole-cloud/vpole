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
import { PlatformActivityView } from './PlatformActivityView'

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
  },
  {
    id: 'audit',
    views: [
      {
        id: 'platform-activity',
        label: 'Platform activity',
        path: '/admin/activity',
        navigation: inMenu,
        component: PlatformActivityView,
        access: 'authenticated',
        available: ({ auth }) => auth.isPlatformAdmin,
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
  window.history.replaceState(null, '', '/admin/activity')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  denied = false
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname !== '/api/v1/platform/audit-records') return requests.unhandled(input, init)
    if (denied) return Promise.resolve(new Response('{}', { status: 403 }))
    return jsonResponse({
      items: [
        {
          id: 'p1',
          actionId: 'pole/tenant-quota.updated',
          occurredAtUtc: '2026-12-09T10:00:00Z',
          actor: { kind: 'User', userId: 'admin-1', email: 'admin@example.test' },
          subjects: [{ type: 'pole/tenant', id: 't1', name: 'Alpha', resourceGroupId: null }],
          changes: [
            { field: 'limits.webServiceCount', values: { before: 'unlimited', after: '3' } },
          ],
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

async function render(isPlatformAdmin: boolean) {
  const tenant = { id: 'active', name: 'active', role: 'Owner' as const, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'http://localhost', token: 'token', tenantId: 'active' }}
        auth={{
          userId: 'user',
          isPlatformAdmin,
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

it('shows platform activity to a platform administrator without a tenant header', async () => {
  await render(true)

  expect(navLabels()).toContain('Platform activity')
  expect(text()).toContain('Updated')
  expect(text()).toContain('By admin@example.test on tenant Alpha')
  expect(text()).toContain('limits.webServiceCount: unlimited → 3')
  expect(text()).not.toContain('Admins only')
  const [, init] = fetchMock.mock.calls.at(-1)!
  expect(new Headers(init?.headers).has('X-Pole-Tenant-ID')).toBe(false)
})

it('hides platform activity from other readers and never reads it', async () => {
  await render(false)

  expect(navLabels()).not.toContain('Platform activity')
  expect(text()).toContain('Platform activity is available to platform administrators.')
  expect(fetchMock).not.toHaveBeenCalled()
})

it('offers platform subjects in the resource type filter and sends it', async () => {
  await render(true)
  const select = [...container.querySelectorAll<HTMLSelectElement>('form select')].at(-1)!
  expect([...select.options].map((option) => option.value)).toContain('pole/compute-profile')

  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value')!.set!.call(
      select,
      'pole/compute-profile',
    )
    select.dispatchEvent(new Event('change', { bubbles: true }))
  })
  await act(async () =>
    container.querySelector<HTMLButtonElement>('form button[type="submit"]')!.click(),
  )

  const query = new URL(String(fetchMock.mock.calls.at(-1)![0])).searchParams
  expect(query.get('subjectType')).toBe('pole/compute-profile')
})

it('shows a refusal when the server denies the platform view', async () => {
  denied = true
  await render(true)
  expect(text()).toContain('Activity unavailable')
  expect(text()).toContain('platform administrators')
})
