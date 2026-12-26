// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../../test/inMenu'
import { act, useState } from 'react'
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
  const [id, setId] = useState('svc-1')
  return (
    <>
      <ResourceActivity resourceType="pole/web-service" resourceId={id} />
      <button type="button" onClick={() => setId('svc-2')}>
        Open another service
      </button>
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
      {
        id: 'activity',
        label: 'Activity',
        path: '/activity',
        navigation: inMenu,
        component: () => null,
        access: 'tenant',
      },
    ],
    resourceTypes: [
      { id: 'pole/web-service', label: 'Web service', viewId: 'activity-test' },
      { id: 'pole/gitops-source', label: 'GitOps source', viewId: 'activity-test' },
    ],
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
let members: () => Promise<Response>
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
  members = () => jsonResponse([{ userId: 'user-1', email: 'dev@example.test' }])
  pages = { 'active:first': { items: [record('r1')], nextCursor: null, retentionDays: 90 } }
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname.endsWith('/members')) return members()
    if (url.pathname.startsWith('/api/v1/gitops/'))
      return url.pathname.endsWith('/runs/run-1')
        ? jsonResponse({ id: 'run-1', trigger: 'Manual', requestedByUserId: 'user-1' })
        : jsonResponse({ id: 'src-1', repository: { displayUrl: 'https://git.example/team/shop' } })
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

const historyReads = () =>
  fetchMock.mock.calls.filter(([url]) => String(url).includes('/audit-records/resource'))
const row = (id: string) => container.querySelector(`[data-testid="audit-record-${id}"]`)!
const toggle = (id: string) =>
  act(async () => row(id).querySelector<HTMLButtonElement>('button')!.click())

it('says what happened without repeating the resource of the page', async () => {
  await render()
  expect(row('r1').textContent).toContain('dev changed the image to 1.1')
  expect(text()).toContain('Each record is an action that vPole accepted.')
  expect(text()).toContain('Kept for 90 days.')
  expect(text()).not.toContain('Applied')
  const [url, init] = historyReads()[0]
  const query = new URL(String(url)).searchParams
  expect(query.get('resourceType')).toBe('pole/web-service')
  expect(query.get('resourceId')).toBe('svc-1')
  expect(query.get('pageSize')).toBe('50')
  expect(init?.headers).toEqual(
    expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'active' }),
  )
})

it('opens a record to every recorded field and announces its state', async () => {
  await render()
  const button = row('r1').querySelector('button')!
  expect(button.getAttribute('aria-expanded')).toBe('false')
  expect(button.getAttribute('aria-label')).toBe('Details: dev changed the image to 1.1')
  expect(row('r1').querySelector('table')).toBeNull()

  await toggle('r1')

  expect(button.getAttribute('aria-expanded')).toBe('true')
  expect(document.getElementById(button.getAttribute('aria-controls')!)).not.toBeNull()
  const cells = [...row('r1').querySelectorAll('tbody tr')].map((line) =>
    [...line.children].map((cell) => cell.textContent),
  )
  expect(cells).toEqual([
    ['Image', '1.0', '1.1'],
    ['Environment variables', 'Value is not recorded'],
  ])
  expect(row('r1').textContent).toContain('dev@example.test')

  await toggle('r1')
  expect(row('r1').querySelector('table')).toBeNull()
})

it('keeps a hidden resource without a name, an ID and a link', async () => {
  pages['active:first'] = {
    items: [
      record('r1', {
        actionId: 'pole/resource-connection.created',
        changes: [],
        subjects: [
          { type: 'pole/web-service', id: 'svc-1', name: 'orders', resourceGroupId: 'g1' },
          { type: 'pole/web-service', id: null, name: null, resourceGroupId: null, hidden: true },
          {
            type: 'pole/resource-connection',
            id: null,
            name: null,
            resourceGroupId: null,
            hidden: true,
          },
        ],
      }),
    ],
    nextCursor: null,
    retentionDays: 90,
  }
  await render()
  await toggle('r1')
  expect(text()).toContain('to a resource that you cannot see')
  expect(row('r1').textContent).toContain('Web service that you cannot see')
  expect(row('r1').querySelectorAll('a')).toHaveLength(0)
  expect(text()).not.toContain('null')
})

const source = (provider: string, attribution: string | null, attributionUrl: string | null) => ({
  provider,
  database: `${provider}-data`,
  builtAtUtc: '2026-12-01T00:00:00Z',
  attribution,
  attributionUrl,
})
const withRequest = record('r1', {
  requestContext: {
    clientAddress: '81.2.69.7',
    userAgent: 'Mozilla/5.0 Test',
    sessionId: 'session-1',
    network: {
      attributes: [
        { name: 'country', value: 'United Kingdom', source: 0 },
        { name: 'city', value: 'London', source: 0 },
        { name: 'asn', value: 'AS20712', source: 1 },
        { name: 'asName', value: 'Andrews & Arnold', source: 1 },
        { name: 'asDomain', value: 'aa.net.uk', source: 1 },
      ],
      sources: [
        source('DB-IP', 'IP Geolocation by DB-IP', 'https://db-ip.com'),
        source('DB-IP', 'IP Geolocation by DB-IP', 'https://db-ip.com'),
        source('Local', null, 'javascript:alert(1)'),
      ],
    },
  },
})

it('credits each source of location data once, also while no record is open', async () => {
  pages['active:first'] = { items: [withRequest], nextCursor: null, retentionDays: 90 }
  await render('active', 'Owner')
  expect(text()).toContain('Location data: IP Geolocation by DB-IP, Local.')
  const credits = [...container.querySelectorAll('.activity-footnote a')]
  expect(credits.map((link) => [link.textContent, link.getAttribute('href')])).toEqual([
    ['IP Geolocation by DB-IP', 'https://db-ip.com'],
  ])
  expect(text()).not.toContain('81.2.69.7')

  await toggle('r1')

  for (const part of [
    '81.2.69.7',
    'London, United Kingdom, AS20712 Andrews & Arnold (aa.net.uk)',
    'DB-IP, DB-IP-data, ',
    'Mozilla/5.0 Test',
    'session-1',
  ])
    expect(row('r1').textContent).toContain(part)
})

it('shows loading, then an empty timeline', async () => {
  const held = deferred<Response>()
  pages['active:first'] = held.promise
  await render()
  expect(text()).toContain('Loading actions')
  await act(async () =>
    held.resolve(new Response(JSON.stringify({ items: [], nextCursor: null, retentionDays: 90 }))),
  )
  expect(text()).toContain('No actions yet')
})

it('explains a refused read without showing a server message', async () => {
  pages['active:first'] = 403
  await render()
  expect(text()).toContain('Activity unavailable')
  expect(text()).not.toContain('raw-secret-canary')
})

it('keeps the last page and offers another try when a later read fails', async () => {
  await render()
  await toggle('r1')
  pages['active:first'] = 503
  await click('Simulate accepted change')
  expect(text()).toContain('Activity is unavailable.')
  expect(row('r1').querySelector('table')).not.toBeNull()
  expect(text()).not.toContain('raw-secret-canary')
  expect([...container.querySelectorAll('button')].map((item) => item.textContent)).toContain(
    'Try again',
  )
})

it('keeps the whole address while the names of the members are unknown', async () => {
  members = () => Promise.resolve(new Response('raw-secret-canary', { status: 503 }))
  await render()
  expect(row('r1').textContent).toContain('dev@example.test changed the image to 1.1')
  expect(text()).not.toContain('raw-secret-canary')
})

it('reads the members once for the pages of several resources', async () => {
  await render()
  await click('Open another service')
  expect(historyReads()).toHaveLength(2)
  expect(text()).toContain('dev changed the image of orders to 1.1')
  expect(fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/members'))).toHaveLength(1)
})

it('names who started a run when every record of the resource is by GitOps', async () => {
  const actor: AuditRecord['actor'] = {
    kind: 'Automation',
    sourceType: 'pole/gitops-source',
    sourceId: 'src-1',
    runId: 'run-1',
    requestedBy: null,
  }
  pages['active:first'] = {
    items: [record('r1', { actor })],
    nextCursor: null,
    retentionDays: 90,
  }
  await render('active', 'Owner')
  await act(async () =>
    container.querySelector<HTMLElement>('[data-testid="audit-record-r1"] button')!.click(),
  )
  expect(text()).toContain('Started bydev@example.test')
})

it('does not read the members when no record names a person', async () => {
  pages['active:first'] = {
    items: [record('r1', { actor: { kind: 'System', component: 'retention' } })],
    nextCursor: null,
    retentionDays: 90,
  }
  await render()
  expect(text()).toContain('vPole changed the image to 1.1')
  expect(fetchMock).toHaveBeenCalledTimes(1)
})

it('pages older and newer by cursor', async () => {
  pages['active:first'] = { items: [record('r1')], nextCursor: 'cursor-1', retentionDays: 90 }
  pages['active:cursor-1'] = {
    items: [record('r2', { actionId: 'pole/web-service.redeployed', changes: [] })],
    nextCursor: null,
    retentionDays: 90,
  }
  await render()
  await click('Show older')
  expect(text()).toContain('dev started another deployment of the web service')
  expect(text()).not.toContain('changed the image')
  await click('Show newer')
  expect(text()).toContain('changed the image')
})

it('does not show the previous tenant or role activity after a switch', async () => {
  pages['active:first'] = {
    items: [
      record('r1', { visibility: 'Administrators', actionId: 'pole/web-service.secret-read' }),
    ],
    nextCursor: null,
    retentionDays: 90,
  }
  await render('active', 'Owner')
  expect(text()).toContain('Secret read')
  await toggle('r1')
  expect(text()).toContain('Only administrators see this record.')

  const held = deferred<Response>()
  pages['active:first'] = held.promise
  await render('active', 'Viewer')
  expect(text()).not.toContain('Secret read')
  await act(async () =>
    held.resolve(new Response(JSON.stringify({ items: [], nextCursor: null, retentionDays: 90 }))),
  )
  expect(text()).toContain('No actions yet')

  pages['other:first'] = {
    items: [record('r9', { actionId: 'pole/web-service.created' })],
    nextCursor: null,
    retentionDays: 90,
  }
  await render('other', 'Viewer')
  expect(text()).toContain('dev created the web service')
  expect(text()).not.toContain('Secret read')
  expect(historyReads().at(-1)![1]?.headers).toEqual(
    expect.objectContaining({ 'X-Pole-Tenant-ID': 'other' }),
  )
})

it('refetches the open timeline after a web service change in the console', async () => {
  await render()
  await toggle('r1')
  pages['active:first'] = {
    items: [record('r2', { actionId: 'pole/web-service.redeployed', changes: [] }), record('r1')],
    nextCursor: null,
    retentionDays: 90,
  }

  await click('Simulate accepted change')

  expect(historyReads()).toHaveLength(2)
  expect(text()).toContain('started another deployment')
  // The open record stays open.
  expect(row('r1').querySelector('table')).not.toBeNull()
})
