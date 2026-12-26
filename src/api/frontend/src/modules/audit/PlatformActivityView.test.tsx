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
let email: string | null
let people: () => Promise<Response>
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
  email = 'admin@example.test'
  people = () =>
    jsonResponse({
      items: [
        { userId: 'admin-1', email: 'admin@example.test' },
        { userId: 'admin-2', email: 'grace@example.test' },
      ],
      isTruncated: false,
    })
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname === '/api/v1/platform/audit-records/people') return people()
    if (url.pathname !== '/api/v1/platform/audit-records') return requests.unhandled(input, init)
    if (denied) return Promise.resolve(new Response('{}', { status: 403 }))
    return jsonResponse({
      items: [
        {
          id: 'p1',
          actionId: 'pole/tenant-quota.updated',
          occurredAtUtc: '2026-12-09T10:00:00Z',
          actor: { kind: 'User', userId: 'admin-1', email },
          subjects: [{ type: 'pole/tenant', id: 't1', name: 'Alpha', resourceGroupId: null }],
          changes: [
            { field: 'limits.webServiceCount', values: { before: 'unlimited', after: '3' } },
          ],
        },
      ],
      nextCursor: null,
      retentionDays: 30,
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

const select = (label: string) =>
  [...container.querySelectorAll('label')]
    .find((item) => item.firstChild?.textContent === label)!
    .querySelector('select')!
const choices = (label: string) => [...select(label).options].map((option) => option.text)
const choose = (label: string, value: string) =>
  act(async () => {
    Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value')!.set!.call(
      select(label),
      value,
    )
    select(label).dispatchEvent(new Event('change', { bubbles: true }))
  })
const lastQuery = () =>
  new URL(
    String(fetchMock.mock.calls.filter(([url]) => /audit-records\?/.test(String(url))).at(-1)![0]),
  ).searchParams

it('shows platform activity to a platform administrator without a tenant header', async () => {
  await render(true)

  expect(navLabels()).toContain('Platform activity')
  expect(text()).toContain('admin changed the limits of Alpha: web services from no limit to 3')
  expect(text()).toContain('Kept for 30 days.')
  for (const [, init] of fetchMock.mock.calls)
    expect(new Headers(init?.headers).has('X-Pole-Tenant-ID')).toBe(false)
})

it('hides platform activity from other readers and never reads it', async () => {
  await render(false)

  expect(navLabels()).not.toContain('Platform activity')
  expect(text()).toContain('Platform activity is available to platform administrators.')
  expect(fetchMock).not.toHaveBeenCalled()
})

it('filters by a person and a type of the installation', async () => {
  await render(true)
  expect(choices('Who')).toEqual(['Everyone', 'admin', 'grace', 'vPole'])
  await choose('Who', 'user:admin-2')
  await choose('Resource', 'pole/compute-profile')
  expect(lastQuery().get('actorType')).toBe('User')
  expect(lastQuery().get('actorId')).toBe('admin-2')
  expect(lastQuery().get('subjectType')).toBe('pole/compute-profile')
})

it('keeps the records and the other choices when the people cannot be read', async () => {
  people = () => Promise.resolve(new Response('raw-secret-canary', { status: 503 }))
  await render(true)
  expect(text()).toContain('admin@example.test changed the limits of Alpha')
  expect(choices('Who')).toEqual(['Everyone', 'admin@example.test', 'vPole'])
  expect(text()).not.toContain('raw-secret-canary')
})

it('shows the ID of a person without a recorded address and offers no empty choice', async () => {
  email = null
  people = () =>
    jsonResponse({
      items: [
        { userId: 'admin-1', email: null },
        { userId: 'admin-3', email: null },
        { userId: 'admin-2', email: 'grace@example.test' },
      ],
      isTruncated: false,
    })
  await render(true)
  expect(choices('Who')).toEqual(['Everyone', 'grace@example.test', 'vPole'])

  const entry = container.querySelector('[data-testid="audit-record-p1"]')!
  await act(async () => entry.querySelector('button')!.click())
  const facts = [...entry.querySelectorAll('dl > div')].map((fact) =>
    [...fact.children].map((part) => part.textContent),
  )
  expect(facts).toContainEqual(['Who', 'admin-1'])
  expect(entry.textContent).toContain('Only changes by this person')
})

it('shows whole addresses when the list of people was cut', async () => {
  people = () =>
    jsonResponse({ items: [{ userId: 'admin-1', email: 'admin@example.test' }], isTruncated: true })
  await render(true)
  expect(text()).toContain('admin@example.test changed the limits of Alpha')
})

it('shows a refusal when the server denies the platform view', async () => {
  denied = true
  await render(true)
  expect(text()).toContain('Activity unavailable')
  expect(text()).toContain('platform administrators')
})
