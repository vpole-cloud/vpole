// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { postgresModule } from '../modules/postgres/PostgresModule'
import { resourceGroupsModule, storageModule } from '../modules/platform/PlatformModules'
import { redisModule } from '../modules/redis/RedisModule'
import { seaweedFSModule } from '../modules/seaweedfs/SeaweedFSModule'
import { createAppRegistry } from '../shell/moduleRegistry'
import { jsonResponse, strictFetch } from '../test/http'
import { accessFor } from '../test/permissionCatalog'
import { TestAppShell } from '../test/tenantAccess'
import { overrideTenantAccess, withTenantAccess } from '../test/tenantAccessFetch'

const registry = createAppRegistry([
  postgresModule,
  redisModule,
  seaweedFSModule,
  resourceGroupsModule,
  storageModule,
])
const forms = [
  { path: '/postgres/new', resource: 'PostgreSQL', create: 'Create PostgreSQL' },
  { path: '/redis/new', resource: 'Redis', create: 'Create Redis' },
  { path: '/seaweedfs/new', resource: 'SeaweedFS', create: 'Create SeaweedFS' },
]
const refused = () => jsonResponse({ status: 503, title: 'Try later.' }, 503)
const paged = (items: unknown[]) =>
  jsonResponse({ items, pageNumber: 1, pageSize: 200, totalCount: items.length })

let root: Root
let container: HTMLDivElement
/** What each read of the forms answers; a test replaces the one it is about. */
let answers: Record<string, (query: URLSearchParams) => Response | Promise<Response>>
const requests = strictFetch()

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  sessionStorage.clear()
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  const profile = () => jsonResponse([{ id: 'one', displayName: 'One', isDefault: true }])
  answers = {
    '/resource-groups': () => paged([{ id: 'group', name: 'Applications', tags: [] }]),
    '/isolation-scopes': () =>
      jsonResponse([
        {
          id: 'scope',
          resourceGroupId: 'group',
          name: 'Production',
          isDefault: true,
          lifecycle: 'active',
        },
      ]),
    '/deployment-targets/available': () => jsonResponse([{ id: 'east', displayName: 'East' }]),
    '/compute-profiles/available': profile,
    '/storage-profiles': profile,
    '/supported-versions': () => jsonResponse({ from: 16, to: 17 }),
    '/seaweedfs/capacity': () => jsonResponse({ storageGb: 1, workloadInstances: 4 }),
  }
  requests.reset()
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    const path = url.pathname.replace(/\/$/, '')
    const answer = Object.entries(answers).find(([end]) => path.endsWith(end))?.[1]
    if (answer) return Promise.resolve(answer(url.searchParams))
    if (/\/(postgres|redis-services|seaweedfs)$/.test(path)) return Promise.resolve(paged([]))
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

async function open(path: string, isPlatformAdmin = false) {
  window.history.replaceState({}, '', path)
  const tenant = { id: 'alpha', name: 'Alpha', role: 'Owner' as const, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'http://localhost', token: 'token' }}
        auth={{ userId: 'user', isPlatformAdmin, logout: () => {} }}
        tenants={{
          items: [tenant],
          activeTenant: tenant,
          activeTenantId: tenant.id,
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
  await vi.waitFor(async () => {
    await act(async () => {})
    expect(field('Compute profile')).toBeTruthy()
    expect(container.textContent).not.toContain('Loading choices…')
  })
}
const field = (label: string) =>
  [...container.querySelectorAll('label')].find(
    (item) => item.querySelector('.field__label')?.textContent === label,
  )!
/** The notes that name a missing or failed requirement, with the field each belongs to. */
const notes = () =>
  Object.fromEntries(
    [...container.querySelectorAll('.field-missing, .field-error')].map((item) => [
      item.closest('label')!.querySelector('.field__label')!.textContent,
      item.textContent,
    ]),
  )
const link = (text: string) =>
  [...container.querySelectorAll('.field-missing a')]
    .find((item) => item.textContent === text)
    ?.getAttribute('href')
const button = (name: string) =>
  [...container.querySelectorAll('button')].find((item) => item.textContent === name)!
const summary = () =>
  [...container.querySelectorAll('p[role=status]')]
    .map((item) => item.textContent)
    .find((text) => text?.startsWith('Not possible yet'))
async function select(label: string, value: string) {
  await act(async () => {
    const control = field(label).querySelector('select')!
    control.value = value
    control.dispatchEvent(new Event('change', { bubbles: true }))
  })
}

describe.each(forms)('$resource form', ({ path, resource, create }) => {
  it('says nothing and can be sent while every requirement is there', async () => {
    await open(path)
    expect(notes()).toEqual({})
    expect(summary()).toBeUndefined()
    expect(button(create).disabled).toBe(false)
  })

  it('names only the missing storage profile and links it for a platform administrator', async () => {
    answers['/storage-profiles'] = () => jsonResponse([])
    await open(path, true)
    expect(notes()).toEqual({
      'Storage profile': `No storage profile is available for ${resource}. A platform administrator can add one. Open storage profiles`,
    })
    expect(link('Open storage profiles')).toBe('/admin/storage')
    expect(summary()).toBe('Not possible yet. See: Storage profile.')
    expect(button(create).disabled).toBe(true)
    const control = field('Storage profile').querySelector('select')!
    const described = control.getAttribute('aria-describedby')!.split(' ')
    expect(described.map((id) => document.getElementById(id)?.textContent).join()).toContain(
      'No storage profile is available',
    )
  })

  it('gives no link to a page that the user cannot open', async () => {
    answers['/storage-profiles'] = () => jsonResponse([])
    await open(path)
    expect(Object.keys(notes())).toEqual(['Storage profile'])
    expect(container.querySelector('.field-missing a')).toBeNull()
  })

  it('does not call a failed load a missing requirement', async () => {
    answers['/storage-profiles'] = refused
    await open(path)
    expect(notes()).toEqual({
      'Storage profile': expect.stringMatching(/^Storage profiles could not be loaded\. /),
    })
    expect(field('Storage profile').querySelector('option')!.textContent).toBe(
      'Could not be loaded',
    )
    expect(button(create).disabled).toBe(true)

    const healthy = () => jsonResponse([{ id: 'one', displayName: 'One', isDefault: true }])
    answers['/storage-profiles'] = healthy
    await act(async () => button('Refresh choices').click())
    await vi.waitFor(() => expect(notes()).toEqual({}))
    expect(button(create).disabled).toBe(false)
  })
})

describe('other requirements', () => {
  const path = '/redis/new'

  it('names the targets that have a profile when the selected one has none', async () => {
    answers['/deployment-targets/available'] = () =>
      jsonResponse(['east', 'west', 'north'].map((id) => ({ id, displayName: id.toUpperCase() })))
    answers['/storage-profiles'] = (query) =>
      jsonResponse(
        query.get('deploymentTargetId') === 'west' ? [{ id: 'w', displayName: 'W' }] : [],
      )
    await open(path)
    // Nothing is missing while the target is not chosen yet.
    expect(notes()).toEqual({})
    expect(field('Storage profile').querySelector('option')?.textContent).toBe(
      'Select a target first',
    )
    expect(button('Create Redis').disabled).toBe(false)
    await select('Deployment target', 'east')
    await vi.waitFor(() =>
      expect(notes()['Storage profile']).toBe(
        'No storage profile for Redis fits EAST. Select WEST, which has one, or ask a platform administrator to add one for EAST.',
      ),
    )
    expect(Object.keys(notes())).toEqual(['Storage profile'])
    await select('Deployment target', 'west')
    await vi.waitFor(() => expect(notes()).toEqual({}))
  })

  it('says that nothing exists when no target has a profile', async () => {
    answers['/deployment-targets/available'] = () =>
      jsonResponse(['east', 'west'].map((id) => ({ id, displayName: id.toUpperCase() })))
    answers['/compute-profiles/available'] = () => jsonResponse([])
    await open(path)
    await select('Deployment target', 'east')
    await vi.waitFor(() =>
      expect(notes()).toEqual({
        'Compute profile':
          'No compute profile is available for Redis. A platform administrator can add one.',
      }),
    )
  })

  it.each([
    ['another target could not be read', 2],
    ['there are more than five other targets', 7],
  ])('speaks only about the selected target when %s', async (_, count) => {
    answers['/deployment-targets/available'] = () =>
      jsonResponse(Array.from({ length: count }, (_, i) => ({ id: `t${i}`, displayName: `T${i}` })))
    const asked = new Set<string>()
    answers['/storage-profiles'] = (query) => {
      asked.add(query.get('deploymentTargetId')!)
      return query.get('deploymentTargetId') === 't0' ? jsonResponse([]) : refused()
    }
    await open(path)
    await select('Deployment target', 't0')
    await vi.waitFor(() =>
      expect(notes()['Storage profile']).toBe(
        'No storage profile for Redis is available on T0. A platform administrator can add one.',
      ),
    )
    await act(async () => {})
    expect([...asked]).toEqual(count > 6 ? ['t0'] : ['t0', 't1'])
    expect(notes()['Storage profile']).toContain('available on T0')
  })

  it('names a missing target, and nothing that depends on it', async () => {
    answers['/deployment-targets/available'] = () => jsonResponse([])
    await open(path)
    expect(notes()).toEqual({
      'Deployment target':
        'No deployment target is available. A platform administrator can add or enable one.',
    })
  })

  it('names a missing isolation scope', async () => {
    answers['/isolation-scopes'] = () => jsonResponse([])
    await open(path)
    expect(Object.keys(notes())).toEqual(['Isolation scope'])
    expect(notes()['Isolation scope']).toContain('A tenant administrator can add one.')
  })

  it('offers to create the first resource group to a user who may', async () => {
    answers['/resource-groups'] = () => paged([])
    await open(path)
    expect(Object.keys(notes())).toEqual(['Resource group'])
    expect(link('Create a resource group')).toBe('/resource-groups/new')
  })

  it('tells missing groups from groups without the permission', async () => {
    const access = accessFor('alpha', 'Viewer')
    overrideTenantAccess('alpha', {
      ...access,
      resourceGroups: { ...access.resourceGroups, groups: { other: ['pole/redis.write'] } },
    })
    await open(path)
    expect(notes()).toEqual({
      'Resource group':
        'Your access does not allow creating Redis in any resource group. A tenant administrator can change it.',
    })
  })

  it('asks for another choice when the selected one disappears', async () => {
    const both = [
      { id: 'one', displayName: 'One' },
      { id: 'two', displayName: 'Two' },
    ]
    answers['/storage-profiles'] = () => jsonResponse(both)
    await open(path)
    await select('Storage profile', 'one')
    expect(notes()).toEqual({})
    answers['/storage-profiles'] = () => jsonResponse([both[1]])
    await act(async () => button('Refresh choices').click())
    await vi.waitFor(() =>
      expect(notes()).toEqual({
        'Storage profile':
          'The selected storage profile is no longer available. Select another one.',
      }),
    )
    expect(field('Storage profile').querySelector('select')!.value).toBe('')
  })

  it('names a PostgreSQL version list that could not be loaded', async () => {
    answers['/supported-versions'] = refused
    await open('/postgres/new')
    expect(notes()).toEqual({
      Version: expect.stringMatching(/^PostgreSQL versions could not be loaded\. /),
    })
    expect(button('Create PostgreSQL').disabled).toBe(true)
  })
})
