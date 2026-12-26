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
    resourceTypes: [
      { id: 'pole/web-service', label: 'Web service', viewId: 'home' },
      { id: 'pole/gitops-source', label: 'GitOps source', viewId: 'home' },
    ],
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

const byGitOps = {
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
  subjects: [{ type: 'pole/web-service', id: 'gone', name: 'legacy', resourceGroupId: null }],
  changes: [],
  visibility: 'ResourceReaders',
  requestContext: null,
}
const byPerson = (id: string, userId: string, email: string) => ({
  ...byGitOps,
  id,
  actor: { kind: 'User', userId, email },
})

let root: Root
let container: HTMLDivElement
let denied: boolean
let records: unknown[]
let nextCursor: string | null
let members: () => Promise<Response>
let gitOps: (path: string) => Promise<Response>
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
  records = [byGitOps]
  nextCursor = null
  members = () =>
    jsonResponse([
      { userId: 'ada', email: 'ada@example.test' },
      { userId: 'vera', email: 'vera@example.test' },
    ])
  gitOps = () => Promise.resolve(new Response('raw-secret-canary', { status: 503 }))
  fetchMock.mockReset().mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname.endsWith('/members')) return members()
    if (url.pathname.startsWith('/api/v1/gitops/')) return gitOps(url.pathname)
    if (url.pathname !== '/api/v1/audit-records') return requests.unhandled(input, init)
    if (denied) return Promise.resolve(new Response('{}', { status: 403 }))
    return jsonResponse({ items: records, nextCursor, retentionDays: 365 })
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

const queries = () =>
  fetchMock.mock.calls
    .map(([url]) => new URL(String(url)))
    .filter((url) => url.pathname === '/api/v1/audit-records')
    .map((url) => Object.fromEntries(url.searchParams))
const field = (label: string) =>
  [...container.querySelectorAll('label')]
    .find((item) => item.firstChild?.textContent === label)!
    .querySelector<HTMLInputElement | HTMLSelectElement>('input, select')!
const choose = (label: string, value: string) =>
  act(async () => {
    const element = field(label)
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(element), 'value')!.set!.call(
      element,
      value,
    )
    element.dispatchEvent(
      new Event(element instanceof HTMLSelectElement ? 'change' : 'input', { bubbles: true }),
    )
  })
const click = (label: string) =>
  act(async () =>
    [...container.querySelectorAll('button')]
      .find((button) => button.textContent === label)!
      .click(),
  )
const row = (id: string) => container.querySelector(`[data-testid="audit-record-${id}"]`)!
const open = (id: string) =>
  act(async () => row(id).querySelector<HTMLButtonElement>('button')!.click())
const goTo = (address: string) => window.history.replaceState(null, '', address)

it.each(['Owner', 'Admin'] as const)('shows tenant activity to %s', async (role) => {
  await render(role)
  expect(navLabels()).toContain('Activity')
  expect(text()).toContain('GitOps started the deletion of legacy')
  expect(text()).toContain('Kept for 365 days.')
})

it.each(['Member', 'Viewer'] as const)('hides tenant activity from %s', async (role) => {
  await render(role)
  expect(navLabels()).not.toContain('Activity')
  expect(text()).not.toContain('legacy')
  expect(text()).toContain('Your access does not include tenant activity.')
  expect(fetchMock).not.toHaveBeenCalled()
})

it('keeps filters in the address and starts again at the first page', async () => {
  goTo('/activity?after=c1')
  await render('Admin')
  expect(queries().at(-1)).toMatchObject({ after: 'c1' })
  await choose('Who', 'user:vera')
  expect(window.location.search).toBe('?who=user%3Avera')
  await choose('Resource', 'pole/web-service')
  expect(queries().at(-1)).toEqual({
    pageSize: '50',
    actorType: 'User',
    actorId: 'vera',
    subjectType: 'pole/web-service',
  })
})

it('reads the filters and the page from the address', async () => {
  goTo(
    '/activity?who=automation&resource=pole%2Fsecret&from=2026-12-01&to=2026-12-02&after=a&after=b',
  )
  await render('Admin')
  expect(field('Who').value).toBe('automation')
  expect(field('Resource').value).toBe('pole/secret')
  expect([field('From').value, field('To').value]).toEqual(['2026-12-01', '2026-12-02'])
  expect(queries().at(-1)).toMatchObject({
    actorType: 'Automation',
    from: new Date(2026, 11, 1).toISOString(),
    to: new Date(2026, 11, 3).toISOString(),
    after: 'b',
  })
})

it('asks for days in order before it applies them', async () => {
  await render('Admin')
  await choose('When', 'dates')
  const before = queries().length
  expect(window.location.search).toBe('')
  await choose('From', '2026-12-05')
  await choose('To', '2026-12-04')
  expect(text()).toContain('The first day must not be after the last one.')
  expect(window.location.search).toBe('?from=2026-12-05')
  await choose('To', '2026-12-06')
  expect(window.location.search).toBe('?from=2026-12-05&to=2026-12-06')
  expect(queries().length).toBe(before + 2)
})

it('keeps the start of a period for all its pages and every render', async () => {
  vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] })
  try {
    vi.setSystemTime(new Date('2026-12-20T10:00:00Z'))
    goTo('/activity?when=7d')
    nextCursor = 'c1'
    await render('Admin')
    await act(async () => vi.advanceTimersByTime(45000))
    await render('Admin')
    await click('Show older')
    expect(window.location.search).toBe('?when=7d&after=c1')
    const starts = queries().map(({ from }) => from)
    expect(new Set(starts)).toEqual(new Set(['2026-12-13T10:00:00.000Z']))
    expect(queries()).toHaveLength(2)
  } finally {
    vi.useRealTimers()
  }
})

it('says what the filters did not find and clears them', async () => {
  records = []
  goTo('/activity?who=user:vera&resource=pole/web-service&when=7d')
  await render('Admin')
  expect(text()).toContain('vera has not changed web services in the last 7 days.')
  await click('Clear filters')
  expect(window.location.search).toBe('')
  expect(text()).toContain('No actions yet')
})

it('shows the whole address when a short name could mean another member', async () => {
  records = [byPerson('p1', 'ada', 'ada@example.test'), byPerson('p2', 'vera', 'vera@example.test')]
  members = () =>
    jsonResponse([
      { userId: 'ada', email: 'ada@example.test' },
      { userId: 'ada-2', email: 'ada@partner.test' },
      { userId: 'vera', email: 'vera@example.test' },
    ])
  await render('Admin')
  expect(row('p1').textContent).toContain('ada@example.test started')
  expect(row('p2').textContent).toContain('vera started')
})

it('keeps the records and the other choices when the members cannot be read', async () => {
  records = [byPerson('p1', 'ada', 'ada@example.test')]
  members = () => Promise.resolve(new Response('raw-secret-canary', { status: 503 }))
  await render('Admin')
  expect(row('p1').textContent).toContain('ada@example.test started')
  expect([...(field('Who') as HTMLSelectElement).options].map((option) => option.text)).toEqual([
    'Everyone',
    'ada@example.test',
    'GitOps and builds',
    'Tokens',
    'vPole',
  ])
  expect(text()).not.toContain('raw-secret-canary')
})

it('names a person of the address who is not a member without showing an ID', async () => {
  records = []
  goTo('/activity?who=user:u-left')
  await render('Admin')
  expect(field('Who').value).toBe('user:u-left')
  expect(text()).toContain('A person who is not a member has not changed anything.')
  expect(text()).not.toContain('u-left')
})

it('does not call a person a former member while the members are unknown', async () => {
  records = []
  members = () => Promise.resolve(new Response('raw-secret-canary', { status: 503 }))
  goTo('/activity?who=user:vera')
  await render('Admin')
  expect(text()).toContain('A person has not changed anything.')
  expect(text()).not.toContain('not a member')
})

it('reads the source and the run of a GitOps record only when it is opened', async () => {
  gitOps = (path) =>
    path.endsWith('/runs/run-1')
      ? jsonResponse({ id: 'run-1', trigger: 'Manual', requestedByUserId: 'vera' })
      : jsonResponse({ id: 'src-1', repository: { displayUrl: 'https://git.example/team/shop' } })
  await render('Admin')
  const reads = () =>
    fetchMock.mock.calls.filter(([url]) => String(url).includes('/gitops/')).length
  expect(reads()).toBe(0)
  await open('r1')
  expect(reads()).toBe(2)
  expect(row('r1').textContent).toContain('team/shop')
  expect(row('r1').textContent).toContain('Started byvera@example.test')
  expect(row('r1').textContent).toContain('Only changes by this source')
})

it.each([
  ['a former member', 'u-left', 200, 'A person who is not a member'],
  ['somebody while the members are unknown', 'vera', 503, 'A person'],
])('says who started a run: %s', async (_, requestedByUserId, status, starter) => {
  gitOps = (path) =>
    path.endsWith('/runs/run-1')
      ? jsonResponse({ id: 'run-1', trigger: 'Manual', requestedByUserId })
      : jsonResponse({ id: 'src-1', repository: { displayUrl: 'https://git.example/team/shop' } })
  if (status !== 200) members = () => Promise.resolve(new Response('raw-secret-canary', { status }))
  await render('Admin')
  await open('r1')
  const facts = [...row('r1').querySelectorAll('dl > div')].map((fact) =>
    [...fact.children].map((part) => part.textContent),
  )
  expect(facts).toContainEqual(['Started by', starter])
})

it('keeps the recorded source when it cannot be read', async () => {
  await render('Admin')
  await open('r1')
  expect(row('r1').textContent).toContain('src-1')
  expect(row('r1').textContent).toContain('Open the run')
  expect(text()).not.toContain('raw-secret-canary')
  expect(container.querySelector('[role="alert"]')).toBeNull()
})

it('links a deleted resource and offers its changes only where a page has them', async () => {
  records = [
    byGitOps,
    {
      ...byGitOps,
      id: 'policy',
      subjects: [{ type: 'pole/backup-policy', id: 'p', name: 'nightly', resourceGroupId: null }],
      actionId: 'pole/backup-policy.deletion-requested',
    },
  ]
  await render('Admin')
  expect(row('r1').querySelector('a')!.getAttribute('href')).toContain('/home')
  await open('r1')
  expect(row('r1').textContent).toContain('All changes of legacy')
  await open('policy')
  expect(row('policy').textContent).toContain('the backup policy nightly')
  expect(row('policy').textContent).not.toContain('All changes')
})

it('opens a record by a click on its row, but not by a click on a link in it', async () => {
  await render('Admin')
  const expanded = () => row('r1').querySelector('button')!.getAttribute('aria-expanded')
  const link = row('r1').querySelector('a')!
  link.addEventListener('click', (event) => event.preventDefault())
  await act(async () => link.click())
  expect(expanded()).toBe('false')
  await act(async () => row('r1').querySelector('time')!.click())
  expect(expanded()).toBe('true')
})

it('shows a refusal when the server denies the tenant view', async () => {
  denied = true
  await render('Owner')
  expect(text()).toContain('Activity unavailable')
  expect(text()).toContain('Your access does not include tenant activity.')
})
