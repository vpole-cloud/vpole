// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster, pausedCluster } from '../../test/cluster'
import { act, useLayoutEffect, type ComponentType } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { resourceNameMaximumLength } from '../../data/resourceName'
import { scopedQueryKey, useQuerySession, type QuerySession } from '../../data/querySession'
import type { AppView } from '../../shell/contracts'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { inMenu } from '../../test/inMenu'
import { deferred, jsonResponse, strictFetch } from '../../test/http'
import { groupAccessFor } from '../../test/permissionCatalog'
import { TestAppShell } from '../../test/tenantAccess'
import {
  isAccessRequest,
  overrideTenantAccess,
  withTenantAccess,
} from '../../test/tenantAccessFetch'
import type { TenantRole } from '../../types'
import { BackupHistoryPage } from './BackupHistoryPage'
import { backupsModule } from './BackupsModule'
import { DatabaseBackupsPage } from './DatabaseBackupsPage'
import { NewBackupPage } from './NewBackupPage'
import { NewStoragePage } from './NewStoragePage'
import { databaseSections } from './pages'
import { ProtectionListPage } from './ProtectionListPage'
import { StorageListPage } from './StorageListPage'
import { StoragePage } from './StoragePage'

const api = 'https://api.test'
const root = '/api/v1/backups'
let session: QuerySession
/** The page itself instead of its lazy import, reporting the query session it renders in. */
function observed<Props extends object>(Page: ComponentType<Props>) {
  return function ObservedPage(props: Props) {
    const current = useQuerySession()
    useLayoutEffect(() => {
      session = current
    }, [current])
    return <Page {...props} />
  }
}
const eager: Record<string, Pick<AppView, 'component' | 'pages'>> = {
  backups: {
    component: observed(ProtectionListPage),
    pages: {
      new: observed(NewBackupPage),
      resource: { component: observed(DatabaseBackupsPage), sections: databaseSections },
    },
  },
  'backup-storage': {
    component: observed(StorageListPage),
    pages: {
      new: observed(NewStoragePage),
      resource: {
        component: observed(StoragePage),
        sections: [{ id: 'overview', label: 'Overview' }],
      },
    },
  },
  'backup-history': { component: observed(BackupHistoryPage) },
}
const place = (id: string, resourceType: string) => ({
  id,
  views: [
    {
      id,
      label: id,
      path: `/${id}`,
      navigation: inMenu,
      component: () => null,
      pages: { new: () => null, resource: { component: () => null, sections: databaseSections } },
      access: 'tenant' as const,
    },
  ],
  resourceTypes: [{ id: resourceType, label: id, viewId: id }],
})
const registry = createAppRegistry([
  {
    ...backupsModule,
    views: backupsModule.views.map((view) => ({ ...view, ...eager[view.id] })),
  },
  place('postgres', 'pole/postgresql'),
  place('secrets', 'pole/secret'),
  place('resource-groups', 'pole/resource-group'),
])

const small = {
  id: 'small',
  displayName: 'Small',
  resources: { requests: { cpuMillis: 250, memoryMi: 256 } },
}
const large = {
  id: 'large',
  displayName: 'Large',
  resources: { requests: { cpuMillis: 2000, memoryMi: 4096 } },
}
const disk = { id: 'disk', displayName: 'Disk', mediaType: 'SSD', performanceTier: 'Standard' }
const bulk = { id: 'bulk', displayName: 'Bulk', mediaType: 'HDD', performanceTier: 'Bulk' }
const hour = 60 * 60 * 1000
const ago = (hours: number) => new Date(Date.now() - hours * hour).toISOString()

const initial = () => ({
  policies: [
    {
      id: 'policy',
      name: 'orders-backups',
      resourceGroupId: 'group',
      resourceType: 'pole/postgresql',
      resourceId: 'orders-id',
      destinationId: 'offsite',
      archiveId: 'archive',
      schedule: '0 2 * * *',
      suspended: false,
      retentionDays: 30,
      revision: 1,
      appliedRevision: 1,
      deleting: false,
      failureCode: null as string | null,
      nextScheduledAt: null as string | null,
      lastSuccessfulBackupAt: ago(0.1) as string | null,
      walArchivingStatus: 'Healthy',
      gitOps: null as object | null,
    },
  ],
  archives: [
    {
      id: 'archive',
      resourceGroupId: 'group',
      resourceType: 'pole/postgresql',
      resourceId: 'orders-id',
      resourceName: 'orders',
      destinationId: 'offsite',
      serverName: 'pg-orders',
      active: true,
      createdAt: '2026-01-01T00:00:00Z',
      supportsPointInTimeRecovery: true,
      storageGiB: 10,
      computeProfile: { id: 'small', name: 'Small', cpuMillis: 250, memoryMi: 256 },
      storageProfile: { id: 'disk', name: 'Disk', mediaType: 'SSD', performanceTier: 'Standard' },
    },
  ],
  destinations: [
    {
      id: 'offsite',
      name: 'offsite-s3',
      resourceGroupId: 'group',
      isolationScopeId: 'scope',
      endpoint: 'https://s3.example.com',
      bucket: 'copies',
      prefix: 'alpha',
      credentialSecretId: 'keys',
      accessKeyIdKey: 'ACCESS_KEY_ID',
      secretAccessKeyKey: 'ACCESS_SECRET_KEY',
      revision: 4,
      gitOps: null as object | null,
    },
  ],
  clusters: [
    {
      id: 'orders-id',
      name: 'orders',
      resourceGroupId: 'group',
      lifecycle: 'Active',
      placement: { isolationScopeId: 'scope' },
    },
    {
      id: 'staging-id',
      name: 'Staging DB',
      resourceGroupId: 'group',
      lifecycle: 'Active',
      placement: { isolationScopeId: 'scope' },
    },
  ],
  operations: [] as object[],
  copies: {
    archive: [
      { backupId: 'older', completedAt: '2026-11-11T02:00:00Z' },
      { backupId: 'newer', completedAt: '2026-11-12T02:00:00Z' },
    ],
  } as Record<string, { backupId: string; completedAt: string }[]>,
  secrets: [
    {
      id: 'keys',
      name: 'storage-keys',
      resourceGroupId: 'group',
      isolationScopeId: 'scope',
      keyNames: ['ACCESS_KEY_ID', 'ACCESS_SECRET_KEY', 'OTHER'],
    },
    { id: 'owned', name: 'owned', resourceGroupId: 'group', keyNames: [], managedBy: {} },
  ],
  compute: [small, large] as object[] | null,
  storage: [disk, bulk] as object[] | null,
})
type Server = ReturnType<typeof initial>
let server: Server
/** Answers of single reads or writes that replace the usual one: a path, or a method and a path. */
let answers: Record<string, () => Promise<Response>>
let writes: {
  method: string
  path: string
  body: Record<string, unknown>
  query: string
  version?: string
}[]
const problem = (title: string, status = 503, code = '') => jsonResponse({ title, code }, status)
const requests = strictFetch()
let container: HTMLDivElement
let domRoot: Root

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: {
      configurable: true,
      value(this: HTMLDialogElement) {
        this.open = true
      },
    },
    close: {
      configurable: true,
      value(this: HTMLDialogElement) {
        this.open = false
      },
    },
  })
  localStorage.clear()
  server = initial()
  answers = {}
  writes = []
  requests.reset()
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input), api)
    const path = url.pathname.replace(/\/$/, '')
    const method = init?.method ?? 'GET'
    if (method !== 'GET')
      writes.push({
        method,
        path: path.replace(root, ''),
        body: init?.body ? JSON.parse(String(init.body)) : {},
        query: url.search,
        version: new Headers(init?.headers).get('If-Match') ?? undefined,
      })
    const answer = answers[`${method} ${path.replace(root, '')}`]
    if (answer) return answer()
    if (method === 'DELETE') return Promise.resolve(new Response(null, { status: 204 }))
    if (method === 'PUT') return jsonResponse({ id: server.policies[0].id, revision: 9 })
    if (method !== 'GET') return jsonResponse({ id: 'written', revision: 9 })
    const copies = /^\/api\/v1\/backups\/archives\/([^/]+)\/backups$/.exec(path)
    if (copies) return jsonResponse(server.copies[copies[1]] ?? [])
    switch (path) {
      case `${root}/policies`:
        return jsonResponse(server.policies)
      case `${root}/archives`:
        return jsonResponse(server.archives)
      case `${root}/destinations`:
        return jsonResponse(server.destinations)
      case `${root}/operations`:
        return jsonResponse({ items: server.operations, nextCursor: null })
      case '/api/v1/postgres':
        return jsonResponse({ items: server.clusters, totalCount: server.clusters.length })
      case '/api/v1/secrets':
        return jsonResponse({ items: server.secrets, nextCursor: null })
      case '/api/v1/resource-groups':
        return jsonResponse({ items: [{ id: 'group', name: 'Applications' }], totalCount: 1 })
      case '/api/v1/resource-groups/group':
        return jsonResponse({ id: 'group', name: 'Applications' })
      case '/api/v1/resource-groups/group/isolation-scopes':
        return jsonResponse([{ id: 'scope', name: 'default' }])
      case '/api/v1/cluster':
        return jsonResponse(openCluster)
      case '/api/v1/compute-profiles/available':
        return server.compute ? jsonResponse(server.compute) : problem('Profiles unavailable')
      case '/api/v1/storage-profiles':
        return server.storage ? jsonResponse(server.storage) : problem('Profiles unavailable')
      default:
        return requests.unhandled(input, init)
    }
  })
  vi.stubGlobal('fetch', withTenantAccess(requests.fetch))
  container = document.createElement('div')
  document.body.append(container)
  domRoot = createRoot(container)
})
afterEach(async () => {
  await act(async () => domRoot.unmount())
  container.remove()
  overrideTenantAccess('alpha')
  requests.verify()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const settle = () => act(async () => new Promise((resolve) => setTimeout(resolve, 5)))
async function render(role: TenantRole = 'Owner', tenantId = 'alpha') {
  const tenant = { id: tenantId, name: tenantId, role, isDefault: true }
  await act(async () =>
    domRoot.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: api, token: 'token' }}
        auth={{ userId: 'user', isPlatformAdmin: false, logout: () => {} }}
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
  await settle()
}
async function open(path: string, role?: TenantRole) {
  window.history.replaceState({}, '', path)
  await act(async () => {
    window.dispatchEvent(new PopStateEvent('popstate', { state: {} }))
  })
  await render(role)
}
/** Reads the lists again, as the page does by itself after a while. */
async function reread(...key: string[]) {
  await act(async () =>
    session.client.refetchQueries({
      queryKey: scopedQueryKey(session, [api, 'alpha'], ['backups', ...key]),
    }),
  )
  await settle()
}
const visible = (element: Element) => !element.closest('[hidden]')
const main = () => container.querySelector('#app-content')!
const dialog = () => container.querySelector('dialog[open]')
const text = () => {
  const copy = main().cloneNode(true) as Element
  for (const hidden of copy.querySelectorAll('[hidden]')) hidden.remove()
  return copy.textContent ?? ''
}
const controls = (name: string) =>
  // The link of a section with a draft says so after its name.
  [...(dialog() ?? container).querySelectorAll<HTMLElement>('button,a,summary')].filter(
    (item) =>
      visible(item) &&
      ([name, `${name} ●, unsaved changes`].includes(item.textContent ?? '') ||
        item.getAttribute('aria-label') === name),
  )
const control = (name: string) => {
  const found = controls(name).at(-1)
  if (!found) throw new Error(`Missing ${name}`)
  return found as HTMLButtonElement
}
async function click(name: string) {
  await act(async () => control(name).click())
  await settle()
}
async function choose(action: string) {
  await click('More actions')
  await click(action)
}
const field = (name: string) => {
  const label = [...container.querySelectorAll('label')].find(
    (item) => visible(item) && item.querySelector('.field__label')?.textContent === name,
  )
  if (!label) throw new Error(`Missing field ${name}`)
  return label.querySelector<HTMLInputElement | HTMLSelectElement>('input,select')!
}
async function fill(name: string, value: string) {
  await act(async () => {
    const control = field(name)
    const prototype =
      control instanceof HTMLSelectElement
        ? HTMLSelectElement.prototype
        : HTMLInputElement.prototype
    Object.getOwnPropertyDescriptor(prototype, 'value')!.set!.call(control, value)
    control.dispatchEvent(
      new Event(control.tagName === 'SELECT' ? 'change' : 'input', { bubbles: true }),
    )
  })
  await settle()
}
async function submit() {
  await act(async () => {
    const form = [...container.querySelectorAll('form')].find(visible)!
    form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
  })
  await settle()
}
const retire = (changes = {}) => {
  server.archives.push({
    ...server.archives[0],
    id: 'old',
    active: false,
    destinationId: 'earlier',
    ...changes,
  })
  server.copies.old = [{ backupId: 'first', completedAt: '2026-10-01T02:00:00Z' }]
}

// --- Lists -------------------------------------------------------------------------------------

const row = (id: string) => container.querySelector(`[data-testid="backup-database-${id}"]`)

it('lists every database with its status and offers to protect one that has no backups', async () => {
  await open('/backups')
  expect(row('orders-id')!.textContent).toContain('Protected')
  expect(row('staging-id')!.textContent).toContain('Not protected')
  await click('Set up backups')
  expect(window.location.pathname + window.location.search).toBe('/backups/new?database=staging-id')
})

it('offers no backups and no copy for a deleted database', async () => {
  server.clusters.forEach((cluster) => (cluster.lifecycle = 'Deleting'))
  await open('/backups')
  expect(row('orders-id')!.textContent).toContain('Database deleted')
  expect(row('staging-id')!.textContent).toContain('Database deleted')
  expect(text()).not.toContain('Not protected')
  expect(row('staging-id')!.textContent).not.toContain('Set up backups')
  await open('/backups/orders-id')
  expect(text()).toContain('They go on by themselves after a restore of the database.')
  expect(text()).toContain('After a restore of the database')
  expect(text()).not.toContain('Back up now')
})

it.each(['policies', 'archives'])('shows no status when the %s cannot be read', async (list) => {
  answers[`GET /${list}`] = () => problem('Store unavailable')
  await open('/backups')
  expect(text()).toContain('Databases could not be loaded')
  expect(text()).toContain('Store unavailable')
  expect(text()).not.toMatch(/Protected|Not protected|No databases/)
  await open('/backups/orders-id')
  expect(text()).toContain('Unable to open these backups.')
  delete answers[`GET /${list}`]
  await click('Try again')
  expect(text()).toContain('Protected')
})

it('says that a state is not known when the operations cannot be read', async () => {
  answers['GET /operations'] = () => problem('Operations unavailable')
  await open('/backups')
  expect(row('orders-id')!.textContent).toContain('State not known')
  expect(row('staging-id')!.textContent).toContain('Not protected')
  expect(text()).toContain('The history could not be loaded')
})

it('neither hides nor invents databases when they cannot be read', async () => {
  answers['GET /api/v1/postgres'] = () => problem('Databases unavailable')
  await open('/backups')
  expect(row('orders-id')!.textContent).toContain('Protected')
  expect(row('staging-id')).toBeNull()
  expect(text()).not.toContain('Deleted database')
  expect(text()).toContain('those without backups may be missing here')
  await open('/backups/staging-id')
  expect(text()).toContain('Unable to open these backups.')
  expect(text()).not.toContain('was not found')
  // Without a single row the list must not say that no database exists.
  server.policies = []
  server.archives = []
  await open('/backups')
  expect(text()).toContain('Databases could not be loaded')
})

it('keeps the last known state and says so when a later read fails', async () => {
  await open('/backups/orders-id')
  answers['GET /policies'] = () => problem('Store unavailable')
  await reread('policies')
  expect(text()).toContain('Protected')
  expect(text()).toContain('Store unavailable The last known state is shown.')
  expect(control('Back up now').disabled).toBe(true)
})

it('does not judge what the access of the reader hides', async () => {
  const viewer = groupAccessFor('alpha', { group: 'Viewer' })
  const without = (id: string) => ({
    ...viewer,
    resourceGroups: {
      all: [],
      groups: { group: viewer.resourceGroups.groups.group.filter((item) => item !== id) },
    },
  })
  overrideTenantAccess('alpha', without('pole/backups.read'))
  server.policies = []
  server.archives = []
  await open('/backups/orders-id')
  expect(text()).toContain('State not known')
  expect(text()).toContain('Your access does not show the backups of this database.')
  expect(text()).not.toContain('Not protected')

  Object.assign(server, initial(), { clusters: [] })
  overrideTenantAccess('alpha', without('pole/postgres.read'))
  await act(async () => domRoot.unmount())
  domRoot = createRoot(container)
  await open('/backups/orders-id')
  expect(text()).toContain('Protected')
  expect(text()).toContain('Backups of a PostgreSQL database')
})

it('opens the page of a database also from the ID of its policy', async () => {
  await open('/backups/policy')
  expect(main().querySelector('h1')!.textContent).toBe('orders')
  await click('Configuration')
  expect(window.location.pathname).toBe('/backups/orders-id/configuration')
  expect(field('Cron schedule (UTC)').value).toBe('0 2 * * *')
})

it('loads one page of the history and keeps the tenant in every request', async () => {
  const item = (id: string) => ({
    id,
    archiveId: 'archive',
    kind: 'Backup',
    state: 'Succeeded',
    createdAt: '2026-11-13T00:00:00Z',
  })
  const usual = requests.fetch.getMockImplementation()!
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input))
    if (url.pathname !== `${root}/operations`) return usual(input, init)
    const older = url.searchParams.get('after')
    return jsonResponse({ items: [item(older ? 'old' : 'new')], nextCursor: older ? null : 'next' })
  })
  await open('/backups/history')
  const shown = (id: string) => container.querySelector(`[data-testid="backup-operation-${id}"]`)
  expect(shown('new')).not.toBeNull()
  await click('Older')
  expect(window.location.search).toBe('?after=next')
  expect(shown('new')).toBeNull()
  expect(shown('old')).not.toBeNull()
  await click('Newer')
  expect(shown('new')).not.toBeNull()
  for (const [, request] of requests.fetch.mock.calls) {
    expect(new Headers(request?.headers).get('X-Pole-Tenant-ID')).toBe('alpha')
    expect(new Headers(request?.headers).get('Authorization')).toBe('Bearer token')
  }
})

it('stays on the copies when the policy of the address is stopped', async () => {
  answers['DELETE /policies/orders-backups'] = () => {
    server.policies = []
    server.archives[0].active = false
    return Promise.resolve(new Response(null, { status: 204 }))
  }
  await open('/backups/policy')
  expect(window.location.pathname).toBe('/backups/orders-id')
  await choose('Stop backups')
  await click('Stop backups')
  expect(text()).toContain('Stopped')
  expect(text()).toContain('Earlier copies in')
})

it.each([
  [false, null, 'The time of the first copy is not known yet.'],
  [true, null, 'The schedule is paused, so no copy is planned.'],
  [false, 'Failed', 'the next planned time, which is not known yet'],
  [true, 'Failed', 'The schedule is paused, so no other copy is planned.'],
])('explains a missing next time: paused %s, last copy %s', async (suspended, state, expected) => {
  Object.assign(server.policies[0], { suspended, lastSuccessfulBackupAt: null })
  if (state)
    server.operations = [
      {
        id: 'op',
        archiveId: 'archive',
        kind: 'Backup',
        state,
        createdAt: ago(1),
        updatedAt: ago(1),
      },
    ]
  await open('/backups/orders-id')
  expect(text()).toContain(expected)
})

it('says why backups are not stopped yet', async () => {
  Object.assign(server.policies[0], { deleting: true, failureCode: 'backup-storage-unreachable' })
  await open('/backups/orders-id')
  expect(text()).toContain('Stopping')
  expect(text()).toContain('The storage could not be reached. backup-storage-unreachable')
})

it('reads the archives again for a policy that was set up elsewhere', async () => {
  const [archive] = server.archives
  server.archives = []
  await open('/backups')
  server.archives = [archive]
  await click('orders')
  expect(text()).toContain('Copies (2)')
})

// --- Copies now, pause and stop ----------------------------------------------------------------

it('sends the same key when a copy is asked for again after an unknown outcome', async () => {
  answers['POST /policies/policy/runs'] = () => Promise.reject(new TypeError('Interrupted'))
  await open('/backups/orders-id')
  await click('Back up now')
  expect(text()).toContain('Interrupted')
  delete answers['POST /policies/policy/runs']
  await click('Back up now')
  await click('Back up now')
  const keys = writes.map((item) => item.body.idempotencyKey)
  expect(keys[0]).toEqual(expect.any(String))
  expect(keys[1]).toBe(keys[0])
  expect(keys[2]).not.toBe(keys[0])
  // Backups that were set up again are other backups, also after an unknown outcome.
  answers['POST /policies/policy/runs'] = () => Promise.reject(new TypeError('Interrupted'))
  await click('Back up now')
  server.policies[0].id = 'second'
  await reread('policies')
  await click('Back up now')
  expect(writes[4].path).toBe('/policies/second/runs')
  expect(writes[4].body.idempotencyKey).not.toBe(writes[3].body.idempotencyKey)
})

it.each([true, false])('changes only the schedule when suspended is %s', async (suspended) => {
  server.policies[0].suspended = suspended
  await open('/backups/orders-id')
  await choose(suspended ? 'Resume schedule' : 'Pause schedule')
  expect(writes).toEqual([
    {
      method: 'PUT',
      path: '/policies/orders-backups',
      query: '',
      version: '"policy.1"',
      body: {
        destination: 'offsite-s3',
        schedule: '0 2 * * *',
        retentionDays: 30,
        suspended: !suspended,
      },
    },
  ])
})

it('stops backups with the reviewed revision, and refuses when they changed meanwhile', async () => {
  await open('/backups/orders-id')
  await choose('Stop backups')
  expect(dialog()!.textContent).toContain('Stop backups of orders?')
  expect(dialog()!.textContent).toContain('stay in the storage and can still be restored')
  server.policies[0].revision = 2
  await reread('policies')
  expect(dialog()!.textContent).toContain('The data changed or could not be refreshed.')
  expect(control('Stop backups').disabled).toBe(true)
  await click('Cancel')
  await choose('Stop backups')
  await click('Stop backups')
  expect(writes).toEqual([
    {
      method: 'DELETE',
      path: '/policies/orders-backups',
      query: '',
      version: '"policy.2"',
      body: {},
    },
  ])
  expect(dialog()).toBeNull()
})

it('leaves only a copy now for backups that Git manages, and explains why', async () => {
  server.policies[0].gitOps = {
    sourceId: 'source',
    sourceUrl: 'https://git.example/config',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  await open('/backups/orders-id')
  expect(controls('Back up now')).toHaveLength(1)
  expect(controls('More actions')).toHaveLength(0)
  expect(controls('Change')).toHaveLength(0)
  expect(text()).toContain('Git')
  await click('Configuration')
  expect(text()).toContain('The configuration of these backups is read-only here.')
  expect(text()).toContain('Git manages it, so change it in the Git source.')
})

it('offers each action only with its permission in the group of the database', async () => {
  retire()
  await open('/backups/orders-id', 'Viewer')
  for (const name of ['Back up now', 'More actions', 'Change', 'Restore'])
    expect(controls(name)).toHaveLength(0)
  expect(text()).toContain('Copies (2)')

  await render('Member')
  await settle()
  expect(controls('Back up now')).toHaveLength(1)
  expect(controls('Restore')).toHaveLength(0)
  await click('Earlier copies in another storage')
  expect(controls('Remove from vPole')).toHaveLength(0)

  overrideTenantAccess('alpha', groupAccessFor('alpha', { another: 'Admin', group: 'Viewer' }))
  await act(async () => domRoot.unmount())
  domRoot = createRoot(container)
  await open('/backups/orders-id')
  expect(controls('Back up now')).toHaveLength(0)

  overrideTenantAccess('alpha', groupAccessFor('alpha', { group: 'Admin' }))
  await act(async () => domRoot.unmount())
  domRoot = createRoot(container)
  await open('/backups/orders-id')
  expect(controls('Back up now')).toHaveLength(1)
  // The section and both copies.
  expect(controls('Restore')).toHaveLength(3)
})

// --- Earlier copies ----------------------------------------------------------------------------

it('finds the copies of a deleted database, restores from them and removes them', async () => {
  retire()
  server.archives.shift()
  server.policies = []
  server.clusters.shift()
  await open('/backups')
  expect(row('orders-id')!.textContent).toContain('Deleted database')
  await click('orders')
  expect(text()).toContain('Copies of a PostgreSQL database that was deleted')
  const restore = main().querySelector<HTMLAnchorElement>('[data-testid="backup-copy-first"] a')!
  expect(restore.getAttribute('href')).toBe('/backups/orders-id/restore?from=old&copy=first')
  await click('Remove from vPole')
  expect(dialog()!.textContent).toContain('can never restore them again')
  await click('Remove from vPole')
  expect(writes).toEqual([
    { method: 'DELETE', path: '/archives/old', query: '?confirmed=true', body: {} },
  ])
  // Nothing is left on the page of the database.
  expect(window.location.pathname).toBe('/backups')
})

it('offers new backups where only earlier copies are left', async () => {
  retire()
  server.archives.shift()
  server.policies = []
  await open('/backups/orders-id')
  expect(text()).toContain('Stopped')
  await click('Set up backups')
  expect(field('Database').value).toBe('orders-id')
})

it('closes a confirmation when the reader loses the permission for it', async () => {
  retire()
  await open('/backups/orders-id')
  await click('Earlier copies in another storage')
  await click('Remove from vPole')
  expect(dialog()).not.toBeNull()
  await render('Member')
  await settle()
  expect(dialog()).toBeNull()
  expect(writes).toEqual([])
})

// --- Restore -----------------------------------------------------------------------------------

it('selects the copy whose restore link was used, also over an open draft', async () => {
  await open('/backups/orders-id')
  const link = (id: string) =>
    act(async () =>
      main().querySelector<HTMLElement>(`[data-testid="backup-copy-${id}"] a`)!.click(),
    )
  await link('older')
  await settle()
  expect(field('Copy').value).toBe('older')
  await fill('Name', 'orders-copy')
  await click('Overview')
  await link('newer')
  await settle()
  expect(field('Copy').value).toBe('newer')
  expect(field('Name').value).toBe('orders-copy')
})

it('restores nothing while new applications are paused, and can check again', async () => {
  // A disabled cluster cannot be asked for its storage classes.
  answers['GET /api/v1/cluster'] = () => jsonResponse(pausedCluster)
  answers['GET /api/v1/storage-profiles'] = () => problem('Storage unavailable')
  await open('/backups/orders-id/restore')
  await vi.waitFor(() => expect(text()).toContain('New applications are paused'))
  expect(field('Name').matches(':disabled')).toBe(true)
  await submit()
  expect(dialog()).toBeNull()
  await vi.waitFor(() => expect(text()).toContain('Storage unavailable'))
  delete answers['GET /api/v1/cluster']
  delete answers['GET /api/v1/storage-profiles']
  await click('Check again')
  await vi.waitFor(() => expect(text()).not.toContain('New applications are paused'))
  await vi.waitFor(() => expect(text()).not.toContain('Storage unavailable'))
  expect(field('Name').matches(':disabled')).toBe(false)
})

it.each(['copy', 'time'] as const)('restores a confirmed %s to a new database', async (kind) => {
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  if (kind === 'time') {
    await act(async () =>
      main().querySelector<HTMLInputElement>('input[type="radio"][value="time"]')!.click(),
    )
    await fill('Date and time', '2026-11-12T12:30:00')
  }
  await submit()
  expect(dialog()!.textContent).toContain('Restore to restored?')
  expect(dialog()!.textContent).toContain('orders is not changed.')
  await click('Create and restore')
  expect(writes).toHaveLength(1)
  const [{ path, body }] = writes
  expect(path).toBe('/archives/archive/restores')
  expect(body).toEqual({
    name: 'restored',
    confirmed: true,
    idempotencyKey: expect.any(String),
    ...(kind === 'copy'
      ? { backupId: 'newer' }
      : { targetTime: new Date('2026-11-12T12:30:00').toISOString() }),
  })
  expect(dialog()).toBeNull()
  // The progress is in the history.
  expect(window.location.pathname).toBe('/backups/orders-id/history')
})

it('gives a restored database the name rule of a new one', async () => {
  await open('/backups/orders-id/restore')
  expect(text()).toContain('Up to 30 lowercase letters, digits or hyphens.')
  for (const refused of ['Orders copy', 'orders-', 'a'.repeat(31)]) {
    await fill('Name', refused)
    await submit()
    expect(dialog()).toBeNull()
  }
  await fill('Name', 'a'.repeat(30))
  await submit()
  expect(dialog()!.textContent).toContain(`Restore to ${'a'.repeat(30)}?`)
})

it('refuses a time before the first copy', async () => {
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  await act(async () =>
    main().querySelector<HTMLInputElement>('input[type="radio"][value="time"]')!.click(),
  )
  await fill('Date and time', '2026-01-01T00:00:00')
  expect(text()).toContain('There is no copy from before this time.')
  await submit()
  expect(dialog()).toBeNull()
})

it.each(['unavailable', 'removed'] as const)(
  'checks the selected copy again when the list becomes %s during the confirmation',
  async (result) => {
    await open('/backups/orders-id/restore')
    await fill('Name', 'restored')
    await submit()
    const pending = deferred<Response>()
    answers['GET /archives/archive/backups'] = () => pending.promise
    const reading = reread('catalog')
    await act(async () =>
      pending.resolve(
        await (result === 'unavailable' ? problem('Catalog unavailable') : jsonResponse([])),
      ),
    )
    await reading
    expect(dialog()!.textContent).toContain('The data changed or could not be refreshed.')
    expect(control('Create and restore').disabled).toBe(true)
    await click('Create and restore')
    expect(writes).toEqual([])
  },
)

it('does not replace a selected copy that is gone', async () => {
  await open('/backups/orders-id/restore?from=archive&copy=gone')
  await fill('Name', 'restored')
  expect(text()).toContain('This copy is no longer in the storage.')
  expect(control('Restore to a new database').disabled).toBe(true)
})

it('keeps the key of a restore after an unknown outcome and a new confirmation', async () => {
  answers['POST /archives/archive/restores'] = () => Promise.reject(new TypeError('Interrupted'))
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  await submit()
  await click('Create and restore')
  expect(dialog()!.textContent).toContain('Interrupted')
  await click('Cancel')
  delete answers['POST /archives/archive/restores']
  // A look at the history does not lose the draft or its key.
  await click('History')
  await click('Restore')
  await submit()
  await click('Create and restore')
  expect(writes).toHaveLength(2)
  expect(writes[1]).toEqual(writes[0])
})

it('does not repeat an accepted restore when reading the lists fails afterwards', async () => {
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  await submit()
  answers['GET /archives'] = () => problem('Archives unavailable')
  await click('Create and restore')
  expect(dialog()).toBeNull()
  expect(text()).toContain('Archives unavailable')
  await click('Try again')
  expect(writes).toHaveLength(1)
})

it('opens the closed settings when the name of the policy is not valid', async () => {
  await open('/backups/new?database=staging-id')
  const hint = 'The name of these backups for Git and the API.'
  await click('More settings')
  await fill('Policy name', 'Not a name')
  await click('More settings')
  expect(text()).not.toContain(hint)
  await submit()
  expect(text()).toContain(hint)
  expect(writes).toHaveLength(0)
})

it('sends only a profile that differs from the original one', async () => {
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  expect(text()).toContain('10 GiB per instance, Small · 250 mCPU · 256 MiB, Disk · SSD · Standard')
  await click('More settings')
  await fill('Compute profile', 'large')
  await fill('Storage per instance (GiB)', '20')
  await submit()
  expect(dialog()!.textContent).toContain(
    'Compute profile: Large · 2000 mCPU · 4096 MiB. Storage profile: Disk · SSD · Standard, 20 GiB per instance.',
  )
  await click('Cancel')
  await click('More settings')
  expect(text()).toContain('Changed from the original: 20 GiB per instance, Large')
  await submit()
  await click('Create and restore')
  expect(writes[0].body).toMatchObject({ computeProfileId: 'large', storageGiB: 20 })
  expect(writes[0].body).not.toHaveProperty('storageProfileId')
})

it('asks for another profile when an original one is gone', async () => {
  server.compute = [large]
  server.storage = [bulk]
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  expect(text()).toContain(
    'The original compute profile, Small · 250 mCPU · 256 MiB, is no longer available.',
  )
  await fill('Compute profile', 'large')
  expect(control('Restore to a new database').disabled).toBe(true)
  await fill('Storage profile', 'bulk')
  await submit()
  await click('Create and restore')
  expect(writes[0].body).toMatchObject({ computeProfileId: 'large', storageProfileId: 'bulk' })
})

it('leaves the original profiles to the server when they cannot be read', async () => {
  server.compute = null
  server.storage = null
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  // The panel with the reason opens by itself.
  expect(text()).toContain('Profiles unavailable')
  expect(field('Compute profile').disabled).toBe(true)
  // It does not close while they are read again.
  const again = deferred<Response>()
  answers['GET /api/v1/compute-profiles/available'] = () => again.promise
  answers['GET /api/v1/storage-profiles'] = () => again.promise
  await act(async () => {
    void session.client.refetchQueries({
      predicate: ({ queryKey }) => JSON.stringify(queryKey).includes('eligib'),
    })
  })
  await settle()
  expect(text()).toContain('Profiles unavailable')
  await act(async () => again.resolve(await problem('Profiles unavailable')))
  await settle()
  await submit()
  await click('Create and restore')
  expect(writes).toHaveLength(1)
  expect(writes[0].body).not.toHaveProperty('computeProfileId')
})

// --- Setup and configuration --------------------------------------------------------------------

const stopAll = () => {
  server.policies = []
  server.archives[0].active = false
}
it.each<[string, TenantRole, string, () => void, string, number]>([
  ['were never set up', 'Owner', 'staging-id', () => {}, 'Staging DB has no backups', 1],
  ['were never set up', 'Viewer', 'staging-id', () => {}, 'Staging DB has no backups', 0],
  [
    'were never set up for a database that is being deleted',
    'Owner',
    'staging-id',
    () => (server.clusters[1].lifecycle = 'Deleting'),
    'Staging DB has no backups',
    0,
  ],
  // The link is in the header of the page.
  ['were stopped', 'Owner', 'orders-id', stopAll, 'The backups of orders are stopped.', 1],
  ['were stopped', 'Viewer', 'orders-id', stopAll, 'The backups of orders are stopped.', 0],
  [
    'belong to a deleted database',
    'Owner',
    'orders-id',
    () => {
      stopAll()
      server.clusters.shift()
    },
    'This database was deleted, so its backups have no configuration.',
    0,
  ],
  [
    'were stopped and the databases cannot be read',
    'Owner',
    'orders-id',
    () => {
      stopAll()
      answers['GET /api/v1/postgres'] = () => problem('Databases unavailable')
    },
    'The backups of orders are stopped.',
    0,
  ],
  [
    'are being stopped',
    'Owner',
    'orders-id',
    () => (server.policies[0].deleting = true),
    'vPole is stopping these backups, so they can no longer be changed.',
    0,
  ],
  [
    'are closed to the reader',
    'Viewer',
    'orders-id',
    () => {},
    'Your access does not let you change these backups.',
    0,
  ],
])(
  'says why there is no form when the backups %s, to an %s',
  async (_, role, id, arrange, reason, links) => {
    arrange()
    await open(`/backups/${id}/configuration`, role)
    expect(text()).toContain(reason)
    expect(text()).not.toContain('read-only')
    expect(controls('Set up backups')).toHaveLength(links)
    if (links)
      expect(control('Set up backups').getAttribute('href')).toBe(`/backups/new?database=${id}`)
  },
)

it('claims nothing about the configuration before the access of the reader is known', async () => {
  const usual = withTenantAccess(requests.fetch)
  vi.stubGlobal('fetch', (input: RequestInfo | URL, init?: RequestInit) =>
    isAccessRequest(input) ? new Promise(() => {}) : usual(input, init),
  )
  for (const id of ['orders-id', 'staging-id']) {
    await open(`/backups/${id}/configuration`)
    expect(text()).toContain('Checking your access…')
    expect(text()).not.toMatch(/Your access does not|has no backups|read-only/)
  }
})

it('says that the reader may not see the backups instead of that there are none', async () => {
  const viewer = groupAccessFor('alpha', { group: 'Viewer' })
  const ids = viewer.resourceGroups.groups.group.filter((item) => item !== 'pole/backups.read')
  overrideTenantAccess('alpha', { ...viewer, resourceGroups: { all: [], groups: { group: ids } } })
  await open('/backups/staging-id/configuration')
  expect(text()).toContain('Your access does not show the backups of this database.')
  expect(text()).not.toContain('has no backups')
})

it.each(['policies', 'archives'])('claims nothing before the %s are read', async (list) => {
  stopAll()
  const read = deferred<Response>()
  answers[`GET /${list}`] = () => read.promise
  await open('/backups/orders-id/configuration')
  expect(text()).toContain('Loading backups…')
  expect(text()).not.toMatch(/has no backups|are stopped/)
  await act(async () =>
    read.resolve(await jsonResponse(list === 'policies' ? [] : server.archives)),
  )
  await settle()
  expect(text()).toContain('The backups of orders are stopped.')
})

it('sets up backups for a database and opens its page', async () => {
  await open('/backups/new?database=staging-id')
  await fill('Storage', 'offsite')
  await submit()
  expect(writes).toEqual([
    {
      method: 'POST',
      path: '/policies',
      query: '',
      body: {
        name: 'staging-db-backups',
        service: { kind: 'PostgresCluster', name: 'Staging DB' },
        destination: 'offsite-s3',
        schedule: '0 2 * * *',
        suspended: false,
        retentionDays: 30,
      },
    },
  ])
  expect(window.location.pathname).toBe('/backups/staging-id')
})

it('shows a taken policy name at its field, which is closed at first', async () => {
  answers['POST /policies'] = () =>
    problem('A backup policy with this name exists', 409, 'backups.policy-name-exists')
  await open('/backups/new?database=staging-id')
  await fill('Storage', 'offsite')
  expect(text()).not.toContain('Policy name')
  await submit()
  expect(field('Policy name').getAttribute('aria-invalid')).toBe('true')
  expect(text()).toContain('Other backups have this name.')
  await fill('Policy name', 'staging-nightly')
  expect(text()).not.toContain('Other backups have this name.')
  delete answers['POST /policies']
  await submit()
  expect(writes.map((item) => item.body.name)).toEqual(['staging-db-backups', 'staging-nightly'])
})

it('forgets a taken policy name when another database is chosen', async () => {
  server.clusters.push({ ...server.clusters[1], id: 'third-id', name: 'third' })
  answers['POST /policies'] = () =>
    problem('A backup policy with this name exists', 409, 'backups.policy-name-exists')
  await open('/backups/new?database=staging-id')
  await fill('Storage', 'offsite')
  await submit()
  expect(text()).toContain('Other backups have this name.')
  await fill('Database', 'third-id')
  expect((field('Policy name') as HTMLInputElement).value).toBe('third-backups')
  expect(text()).not.toContain('Other backups have this name.')
})

it('proposes a policy name that fits the limit, also for a long database name', async () => {
  // The limit falls right after a hyphen, which must not be doubled.
  server.clusters.find((item) => item.id === 'staging-id')!.name = 'orders-of-the-big-web-shop'
  await open('/backups/new?database=staging-id')
  await fill('Storage', 'offsite')
  await submit()
  expect(writes[0].body.name).toBe('orders-of-the-big-web-backups')
})

it('offers only a storage in the group and the isolation scope of the database', async () => {
  const [storage] = server.destinations
  server.destinations.push(
    { ...storage, id: 'other-scope', name: 'other-scope', isolationScopeId: 'other' },
    { ...storage, id: 'other-group', name: 'other-group', resourceGroupId: 'other' },
  )
  await open('/backups/new?database=staging-id')
  const options = [...field('Storage').querySelectorAll('option')].map((item) => item.textContent)
  expect(options).toEqual(['Select a storage', 'offsite-s3'])
  expect([...field('Database').querySelectorAll('option')].map((item) => item.value)).toEqual([
    '',
    'staging-id',
  ])
})

it('keeps a draft through a look at another section and a failed poll', async () => {
  await open('/backups/orders-id/configuration')
  await fill('Cron schedule (UTC)', '0 3 * * *')
  answers['GET /policies'] = () => problem('Store unavailable')
  await reread('policies')
  await click('Overview')
  await click('Configuration')
  expect(field('Cron schedule (UTC)').value).toBe('0 3 * * *')
})

it('reviews a draft against a newer policy before it is saved', async () => {
  answers['PUT /policies/orders-backups'] = () => jsonResponse({ id: 'policy', revision: 3 })
  await open('/backups/orders-id/configuration')
  await fill('Cron schedule (UTC)', '0 3 * * *')
  Object.assign(server.policies[0], { revision: 2, retentionDays: 7 })
  await reread('policies')
  expect(text()).toContain('Someone changed these backups while you were editing.')
  await submit()
  expect(writes).toEqual([])
  await click('Reapply my changes')
  expect(field('Recovery window (days)').value).toBe('7')
  await submit()
  expect(writes[0].version).toBe('"policy.2"')
  expect(writes[0].body).toMatchObject({ schedule: '0 3 * * *', retentionDays: 7 })
  // The list still holds the old revision, which is not a conflict with the accepted change.
  expect(text()).not.toContain('Someone changed')
  expect(field('Cron schedule (UTC)').value).toBe('0 3 * * *')
  expect(control('Save changes').disabled).toBe(true)
  // The next change starts from the accepted one.
  await fill('Recovery window (days)', '14')
  await submit()
  expect(writes[1].version).toBe('"policy.3"')
})

it.each([
  [false, 'The first one starts at the next planned time.'],
  [true, 'The schedule is paused, so choose “Back up now” after the change'],
])('says what a move to another storage does when suspended is %s', async (suspended, first) => {
  server.policies[0].suspended = suspended
  server.destinations.push({ ...server.destinations[0], id: 'second', name: 'second-s3' })
  await open('/backups/orders-id/configuration')
  await fill('Storage', 'second')
  expect(text()).toContain('New copies go to second-s3.')
  expect(text()).toContain(first)
  expect(text()).toContain('vPole no longer removes them when they get old.')
  await submit()
  expect(writes[0].body.destination).toBe('second-s3')
})

it('asks for the name of a storage that the page does not know yet', async () => {
  answers['GET /destinations'] = () => problem('Storages unavailable')
  await open('/backups/orders-id')
  delete answers['GET /destinations']
  await choose('Pause schedule')
  expect(writes[0].body).toMatchObject({ destination: 'offsite-s3', suspended: true })
})

it('changes nothing when the storage of the backups is gone', async () => {
  server.destinations = []
  await open('/backups/orders-id')
  await choose('Pause schedule')
  expect(writes).toEqual([])
  expect(text()).toContain('The storage was not found. Select another one.')
})

it('loads the newer policy after the server refuses a stale change', async () => {
  answers['PUT /policies/orders-backups'] = () => {
    server.policies[0].revision = 2
    return problem('The policy was changed.', 412, 'backups.version-changed')
  }
  await open('/backups/orders-id/configuration')
  await fill('Recovery window (days)', '7')
  await submit()
  expect(text()).toContain('Someone changed these backups while you were editing.')
  await click('Discard my changes')
  expect(field('Recovery window (days)').value).toBe('30')
})

it('keeps the draft for review when the backups were stopped meanwhile', async () => {
  await open('/backups/orders-id/configuration')
  await fill('Cron schedule (UTC)', '0 3 * * *')
  server.policies = []
  server.archives[0].active = false
  await reread()
  expect(text()).toContain('These backups were stopped. Your draft is kept for review.')
  expect(field('Cron schedule (UTC)').value).toBe('0 3 * * *')
  expect(control('Save changes').disabled).toBe(true)
})

it('asks before a draft is lost by leaving the page', async () => {
  await open('/backups/orders-id/configuration')
  await fill('Cron schedule (UTC)', '0 3 * * *')
  await click('Backups')
  expect(dialog()!.textContent).toContain('Discard unsaved changes?')
  await click('Cancel')
  expect(field('Cron schedule (UTC)').value).toBe('0 3 * * *')
  await click('Backups')
  await click('Discard and continue')
  expect(window.location.pathname).toBe('/backups')
})

it('keeps the actions and an open draft when an access poll fails', async () => {
  let accessFails = false
  const usual = withTenantAccess(requests.fetch)
  vi.stubGlobal('fetch', (input: RequestInfo | URL, init?: RequestInit) =>
    accessFails && isAccessRequest(input)
      ? Promise.reject(new TypeError('Failed to fetch'))
      : usual(input, init),
  )
  await open('/backups/orders-id/configuration')
  await fill('Cron schedule (UTC)', '0 3 * * *')
  accessFails = true
  await act(async () => session.client.refetchQueries())
  await settle()
  expect(field('Cron schedule (UTC)').value).toBe('0 3 * * *')
  expect(control('Save changes').disabled).toBe(false)
  expect(controls('Back up now')).toHaveLength(1)
})

it('forgets the restore form and its copies after a tenant switch', async () => {
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  await submit()
  expect(dialog()).not.toBeNull()
  server.policies = []
  server.archives = []
  server.clusters = []
  await render('Owner', 'beta')
  await settle()
  expect(dialog()).toBeNull()
  expect(container.textContent).not.toContain('restored')
  expect(container.textContent).not.toContain('orders')
  expect(writes).toEqual([])
})

it('does not restore from a list of copies that can no longer be read', async () => {
  await open('/backups/orders-id/restore')
  await fill('Name', 'restored')
  answers['GET /archives/archive/backups'] = () => problem('Catalog unavailable')
  await reread('catalog')
  expect(text()).toContain('Catalog unavailable')
  expect(control('Restore to a new database').disabled).toBe(true)
})

it('does not say that there is no copy when the copies cannot be read', async () => {
  answers['GET /archives/archive/backups'] = () => problem('Catalog unavailable')
  await open('/backups/orders-id')
  expect(text()).toContain('Not known: the copies could not be read')
  expect(text()).toContain('This does not mean that they are gone.')
  expect(text()).not.toContain('After the first copy')
})

it('tells the two runs of the repeated hour of a clock change apart', async () => {
  await open('/backups/orders-id')
  await click('Technical details')
  for (const at of ['2026-10-25T00:30:00.000Z', '2026-10-25T01:30:00.000Z']) {
    server.policies[0].nextScheduledAt = at
    await reread('policies')
    expect(text()).toContain(at)
  }
})

// --- Storage -----------------------------------------------------------------------------------

it('connects a storage with the group and the scope of its secret', async () => {
  answers['POST /destinations'] = () => jsonResponse({ id: 'new-one', revision: 1 }, 201)
  await open('/backups/storage/new')
  expect((field('Name') as HTMLInputElement).maxLength).toBe(resourceNameMaximumLength)
  await fill('Name', 'second')
  await fill('S3 endpoint', 'https://s3.example.org')
  await fill('Bucket', 'more-copies')
  expect([...field('Secret').querySelectorAll('option')].map((item) => item.value)).toEqual([
    '',
    'keys',
  ])
  await fill('Secret', 'keys')
  await fill('Key with the secret access key', 'OTHER')
  await submit()
  expect(writes).toEqual([
    {
      method: 'POST',
      path: '/destinations',
      query: '',
      body: {
        name: 'second',
        resourceGroup: 'Applications',
        isolationScope: 'default',
        endpoint: 'https://s3.example.org',
        bucket: 'more-copies',
        prefix: '',
        credentials: {
          secret: 'storage-keys',
          accessKeyIdKey: 'ACCESS_KEY_ID',
          secretAccessKeyKey: 'OTHER',
        },
      },
    },
  ])
  expect(window.location.pathname).toBe('/backups/storage/new-one')
})

it('sends nothing when the isolation scope of the secret is gone', async () => {
  server.secrets[0].isolationScopeId = 'gone'
  await open('/backups/storage/new')
  await fill('Name', 'second')
  await fill('S3 endpoint', 'https://s3.example.org')
  await fill('Bucket', 'more-copies')
  await fill('Secret', 'keys')
  await submit()
  expect(writes).toEqual([])
  expect(text()).toContain('The isolation scope of this secret was not found.')
})

it('names the databases that still have copies in a storage instead of disconnecting it', async () => {
  await open('/backups/storage/offsite')
  await click('Disconnect')
  expect(dialog()!.textContent).toContain('It still keeps copies of orders.')
  expect(control('Disconnect storage').disabled).toBe(true)
})

it('disconnects an unused storage with the reviewed revision', async () => {
  server.policies = []
  server.archives = []
  await open('/backups/storage/offsite')
  await click('Disconnect')
  expect(dialog()!.textContent).toContain('The bucket, its files and the secret stay.')
  await click('Disconnect storage')
  expect(writes).toEqual([
    {
      method: 'DELETE',
      path: '/destinations/offsite-s3',
      query: '',
      version: '"offsite.4"',
      body: {},
    },
  ])
  expect(window.location.pathname).toBe('/backups/storage')
})

it('shows why the server refused to disconnect a storage', async () => {
  // The databases are not known, so only the server can say that the storage is in use.
  answers['GET /archives'] = () => problem('Archives unavailable')
  answers['DELETE /destinations/offsite-s3'] = () =>
    problem('The storage is in use.', 409, 'backups.destination-in-use')
  await open('/backups/storage/offsite')
  await click('Disconnect')
  await click('Disconnect storage')
  expect(dialog()!.textContent).toContain('The storage is in use.')
})
