// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../../test/inMenu'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { deferred, jsonResponse, strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { ResourceActivity } from './ResourceActivity'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { invalidateWebServiceState } from '../web-services/invalidate'
import type { AuditRecord, AuditRecordPage } from './types'

function View() {
  const { api } = useAppServices()
  const scope = useApiScope(api)
  return (
    <>
      <ResourceActivity resourceType="pole/web-service" resourceId="svc-1" />
      <button type="button" onClick={() => void invalidateWebServiceState(scope)}>
        Simulate accepted change
      </button>
    </>
  )
}
const registry = createAppRegistry([
  {
    id: 'test',
    views: [
      {
        id: 'activity-test',
        label: 'Activity test',
        path: '/activity-test',
        navigation: inMenu,
        component: View,
        access: 'tenant',
      },
    ],
    resourceTypes: [{ id: 'pole/web-service', label: 'Web service', viewId: 'activity-test' }],
  },
])

const record = (id: string, overrides: Partial<AuditRecord> = {}): AuditRecord => ({
  id,
  actionId: 'pole/web-service.image-tag-changed',
  occurredAtUtc: '2026-12-09T10:00:00Z',
  actor: { kind: 'User', userId: 'user-1', email: 'dev@example.test' },
  subjects: [{ type: 'pole/web-service', id: 'svc-1', name: 'orders', resourceGroupId: 'g1' }],
  changes: [
    { field: 'image.tag', values: { before: '1.0', after: '1.1' } },
    { field: 'environmentVariables', values: null },
  ],
  visibility: 'ResourceReaders',
  requestContext: null,
  ...overrides,
})

let root: Root
let container: HTMLDivElement
let pages: Record<string, AuditRecordPage | number | Promise<Response>>
const requests = strictFetch()
const fetchMock = requests.fetch

beforeEach(() => {
  requests.reset()
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  window.history.replaceState(null, '', '/activity-test')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  pages = { 'active:first': { items: [record('r1')], nextCursor: null } }
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname !== '/api/v1/audit-records/resource') return requests.unhandled(input, init)
    const tenant = (init?.headers as Record<string, string>)['X-Pole-Tenant-ID']
    const page = pages[`${tenant}:${url.searchParams.get('after') ?? 'first'}`]
    if (page instanceof Promise) return page
    if (typeof page === 'number')
      return Promise.resolve(new Response('raw-secret-canary', { status: page }))
    return page ? jsonResponse(page) : requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(fetchMock))
})

afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
})

async function render(tenantId = 'active', role: 'Owner' | 'Viewer' = 'Viewer') {
  const tenant = { id: tenantId, name: tenantId, role, isDefault: true }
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
          activeTenantId: tenantId,
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
}
const text = () => container.querySelector('#app-content')!.textContent!
async function click(label: string) {
  await act(async () =>
    [...container.querySelectorAll('button')]
      .find((button) => button.textContent === label)!
      .click(),
  )
}

it('shows accepted changes with their actor, subject and changed fields', async () => {
  await render()
  expect(text()).toContain('Image tag changed')
  expect(text()).toContain('Change accepted')
  expect(text()).not.toContain('Applied')
  expect(text()).toContain('By dev@example.test on Web service orders')
  expect(text()).toContain('image.tag: 1.0 → 1.1')
  expect(text()).toContain('environmentVariables changed')
  const [url, init] = fetchMock.mock.calls[0]
  const query = new URL(String(url)).searchParams
  expect(query.get('resourceType')).toBe('pole/web-service')
  expect(query.get('resourceId')).toBe('svc-1')
  expect(query.get('pageSize')).toBe('50')
  expect(init?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'active' }),
  )
})

it('names a subject in a hidden resource group without its ID or name', async () => {
  pages['active:first'] = {
    items: [
      record('r1', {
        subjects: [
          { type: 'pole/web-service', id: 'svc-1', name: 'orders', resourceGroupId: 'g1' },
          { type: 'pole/web-service', id: null, name: null, resourceGroupId: null, hidden: true },
        ],
      }),
    ],
    nextCursor: null,
  }
  await render()
  expect(text()).toContain('on Web service orders, Web service in a hidden resource group')
  expect(text()).not.toContain('null')
})

it('shows where a request came from and credits the network data sources', async () => {
  pages['active:first'] = {
    items: [
      record('r1', {
        requestContext: {
          clientAddress: '81.2.69.7',
          userAgent: 'Mozilla/5.0 Test',
          sessionId: 'session-1',
          network: {
            attributes: [
              { name: 'countryCode', value: 'GB', source: 0 },
              { name: 'country', value: 'United Kingdom', source: 0 },
              { name: 'city', value: 'London', source: 0 },
              { name: 'asn', value: 'AS20712', source: 1 },
              { name: 'asName', value: 'Andrews & Arnold', source: 1 },
              { name: 'asDomain', value: 'aa.net.uk', source: 1 },
            ],
            sources: [
              {
                provider: 'DB-IP',
                database: 'DBIP-City-Lite',
                builtAtUtc: '2026-12-01T00:00:00Z',
                attribution: 'IP Geolocation by DB-IP',
                attributionUrl: 'https://db-ip.com',
              },
              {
                provider: 'DB-IP',
                database: 'DBIP-ASN-Lite',
                builtAtUtc: '2026-12-01T00:00:00Z',
                attribution: 'IP Geolocation by DB-IP',
                attributionUrl: 'https://db-ip.com',
              },
              {
                provider: 'Local',
                database: 'asn',
                builtAtUtc: '2026-12-01T00:00:00Z',
                attribution: null,
                attributionUrl: 'javascript:alert(1)',
              },
            ],
          },
        },
      }),
      record('r2'),
    ],
    nextCursor: null,
  }
  await render('active', 'Owner')

  const request = container.querySelector('[data-testid="audit-record-r1"] [aria-label="Request"]')!
  expect(request.textContent).toContain(
    'From 81.2.69.7 · London, United Kingdom · AS20712 Andrews & Arnold (aa.net.uk)',
  )
  expect(request.textContent).toContain('User agent: Mozilla/5.0 Test · Session session-1')
  expect(request.textContent).toContain('Network data: IP Geolocation by DB-IP, Local')
  const links = [...request.querySelectorAll('a')]
  expect(links.map((link) => [link.textContent, link.getAttribute('href')])).toEqual([
    ['IP Geolocation by DB-IP', 'https://db-ip.com'],
  ])
  expect(
    container.querySelector('[data-testid="audit-record-r2"] [aria-label="Request"]'),
  ).toBeNull()
})

it('shows loading, then an empty timeline', async () => {
  const held = deferred<Response>()
  pages['active:first'] = held.promise
  await render()
  expect(text()).toContain('Loading activity')
  await act(async () => held.resolve(new Response(JSON.stringify({ items: [], nextCursor: null }))))
  expect(text()).toContain('No accepted changes are recorded for this resource yet.')
})

it('explains a refused read without showing a server message', async () => {
  pages['active:first'] = 403
  await render()
  expect(text()).toContain('Activity unavailable')
  expect(text()).not.toContain('raw-secret-canary')
})

it('keeps the last page marked stale when a refresh fails', async () => {
  await render()
  pages['active:first'] = 503
  await click('Refresh activity')
  expect(text()).toContain('may be out of date')
  expect(text()).toContain('Image tag changed')
  expect(text()).not.toContain('raw-secret-canary')
})

it('pages older and newer by cursor', async () => {
  pages['active:first'] = { items: [record('r1')], nextCursor: 'cursor-1' }
  pages['active:cursor-1'] = {
    items: [record('r2', { actionId: 'pole/web-service.redeployed', changes: [] })],
    nextCursor: null,
  }
  await render()
  await click('Older activity')
  expect(text()).toContain('Redeployed')
  expect(text()).not.toContain('Image tag changed')
  await click('Newer activity')
  expect(text()).toContain('Image tag changed')
})

it('does not show the previous tenant or role activity after a switch', async () => {
  pages['active:first'] = {
    items: [
      record('r1', { visibility: 'Administrators', actionId: 'pole/web-service.secret-read' }),
    ],
    nextCursor: null,
  }
  await render('active', 'Owner')
  expect(text()).toContain('Secret read')
  expect(text()).toContain('Admins only')

  const held = deferred<Response>()
  pages['active:first'] = held.promise
  await render('active', 'Viewer')
  expect(text()).not.toContain('Secret read')
  await act(async () => held.resolve(new Response(JSON.stringify({ items: [], nextCursor: null }))))
  expect(text()).toContain('No accepted changes')

  pages['other:first'] = {
    items: [record('r9', { actionId: 'pole/web-service.created' })],
    nextCursor: null,
  }
  await render('other', 'Viewer')
  expect(text()).toContain('Created')
  expect(text()).not.toContain('Secret read')
  expect(fetchMock.mock.calls.at(-1)![1]?.headers).toEqual(
    expect.objectContaining({ 'X-Pole-Tenant-ID': 'other' }),
  )
})

it('refetches the open timeline after a web service change in the console', async () => {
  await render()
  expect(text()).toContain('Image tag changed')
  pages['active:first'] = {
    items: [record('r2', { actionId: 'pole/web-service.redeployed', changes: [] }), record('r1')],
    nextCursor: null,
  }

  await click('Simulate accepted change')

  expect(
    fetchMock.mock.calls.filter(([url]) => String(url).includes('/audit-records/resource')),
  ).toHaveLength(2)
  expect(text()).toContain('Redeployed')
})
