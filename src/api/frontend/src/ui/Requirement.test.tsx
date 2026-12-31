// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster, pausedCluster } from '../test/cluster'
import { act, useLayoutEffect, type ComponentType } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useQuerySession, type QuerySession } from '../data/querySession'
import { computeProfilesModule } from '../modules/compute-profiles/ComputeProfilesModule'
import { NewPostgresPage } from '../modules/postgres/NewPostgresPage'
import { postgresModule } from '../modules/postgres/PostgresModule'
import { resourceGroupsModule, storageModule } from '../modules/platform/PlatformModules'
import { NewRedisPage } from '../modules/redis/NewRedisPage'
import { redisModule } from '../modules/redis/RedisModule'
import { NewSeaweedFSPage } from '../modules/seaweedfs/NewSeaweedFSPage'
import { seaweedFSModule } from '../modules/seaweedfs/SeaweedFSModule'
import type { AppModule } from '../shell/contracts'
import { createAppRegistry } from '../shell/moduleRegistry'
import { jsonResponse, strictFetch } from '../test/http'
import { accessFor } from '../test/permissionCatalog'
import { TestAppShell } from '../test/tenantAccess'
import { overrideTenantAccess, withTenantAccess } from '../test/tenantAccessFetch'

let querySession: QuerySession
/** A module whose creation page also reports the query session it renders in. */
function observed(module: AppModule, NewPage: ComponentType): AppModule {
  function ObservedPage() {
    const session = useQuerySession()
    useLayoutEffect(() => {
      querySession = session
    }, [session])
    return <NewPage />
  }
  return {
    ...module,
    views: module.views.map((view) => ({
      ...view,
      pages: view.pages && { ...view.pages, new: ObservedPage },
    })),
  }
}
const registry = createAppRegistry([
  observed(postgresModule, NewPostgresPage),
  observed(redisModule, NewRedisPage),
  observed(seaweedFSModule, NewSeaweedFSPage),
  resourceGroupsModule,
  computeProfilesModule,
  storageModule,
])
const forms = [
  { path: '/postgres/new', resource: 'PostgreSQL', create: 'Create database' },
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
/** The bodies the forms sent. */
let sent: unknown[]
const requests = strictFetch()

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  sessionStorage.clear()
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  const resources = { requests: { cpuMillis: 100, memoryMi: 128 } }
  const profile = () =>
    jsonResponse([{ id: 'one', displayName: 'One', isDefault: true, resources }])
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
    '/cluster': () => jsonResponse(openCluster),
    '/compute-profiles/available': profile,
    '/storage-profiles': profile,
    '/supported-versions': () => jsonResponse({ from: 16, to: 17 }),
    '/seaweedfs/capacity': () => jsonResponse({ storageGb: 1, workloadInstances: 4 }),
  }
  sent = []
  requests.reset()
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    const path = url.pathname.replace(/\/$/, '')
    if (init?.method === 'POST') {
      sent.push(JSON.parse(String(init.body)))
      return jsonResponse({ status: 503, title: 'Not in this test' }, 503)
    }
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
    expect(field('Resource group')).toBeTruthy()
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

async function fill(label: string, value: string) {
  await act(async () => {
    const control = field(label).querySelector('input')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(control, value)
    control.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
const submit = (name: string) => act(async () => button(name).click())
/** The labels of the controls that the browser refuses to send. */
const invalid = () =>
  [...container.querySelectorAll<HTMLSelectElement>('form :invalid')]
    .filter((item) => item.matches('input, select'))
    .map((item) => item.closest('label')!.querySelector('.field__label')!.textContent)
/** Reads the choices again: with the button of the form, or as a realtime hint does. */
const refresh = () =>
  act(async () => {
    const reread = button('Refresh choices')
    if (reread) reread.click()
    else await querySession.client.refetchQueries({ type: 'active' })
  })
const moreSettings = () =>
  act(async () =>
    [...container.querySelectorAll('summary')]
      .find((item) => item.querySelector('h2')?.textContent === 'More settings')!
      .click(),
  )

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

  it('links the missing compute profile for a platform administrator', async () => {
    answers['/compute-profiles/available'] = () => jsonResponse([])
    await open(path, true)
    expect(notes()).toEqual({
      'Compute profile': `No compute profile is available for ${resource}. A platform administrator can add one. Open compute profiles`,
    })
    expect(link('Open compute profiles')).toBe('/admin/compute-profiles')
  })

  it('gives no link to a page that the user cannot open', async () => {
    answers['/compute-profiles/available'] = () => jsonResponse([])
    answers['/storage-profiles'] = () => jsonResponse([])
    await open(path)
    expect(Object.keys(notes()).sort()).toEqual(['Compute profile', 'Storage profile'])
    expect(container.querySelector('.field-missing a')).toBeNull()
  })

  it('says above the form that new applications are paused, and works again after a check', async () => {
    let paused = true
    answers['/cluster'] = () => jsonResponse(paused ? pausedCluster : openCluster)
    await open(path)
    const notice = () =>
      [...container.querySelectorAll('[role=alert]')].find((item) =>
        item.textContent?.includes('New applications are paused'),
      )
    await vi.waitFor(() =>
      expect(notice()?.textContent).toContain('What already runs keeps running.'),
    )
    // The answer has no cause, so the page must not claim one.
    expect(notice()!.textContent).not.toMatch(/turned|isolation|NetworkPolicy|disabled/i)
    expect(button(create).disabled).toBe(true)
    expect(container.querySelector('fieldset')!.disabled).toBe(true)

    paused = false
    await act(async () => button('Check again').click())
    await vi.waitFor(() => expect(notice()).toBeUndefined())
    await vi.waitFor(() => expect(button(create).disabled).toBe(false))
  })

  // The storage list needs the connection of the cluster, so it fails while the cluster is disabled.
  it('reads the choices again when a disabled cluster is back', async () => {
    let disabled = true
    const profiles = answers['/storage-profiles']
    answers['/cluster'] = () => jsonResponse(disabled ? pausedCluster : openCluster)
    answers['/storage-profiles'] = (query) => (disabled ? refused() : profiles(query))
    await open(path)
    await vi.waitFor(() => expect(button('Check again')).toBeTruthy())
    expect(button(create).disabled).toBe(true)

    disabled = false
    await act(async () => button('Check again').click())
    await vi.waitFor(() => expect(button(create).disabled).toBe(false))
    expect(notes()).toEqual({})
  })

  it('stays usable when the state of the cluster cannot be read', async () => {
    answers['/cluster'] = refused
    await open(path)
    expect(container.textContent).not.toContain('New applications are paused')
    expect(button(create).disabled).toBe(false)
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

describe.each(forms)('sending the $resource form', ({ path, create }) => {
  const complete = async () => {
    await fill('Name', 'orders')
  }

  it('sends the offered choices', async () => {
    await open(path)
    await complete()
    expect(invalid()).toEqual([])
    await submit(create)
    expect(sent).toHaveLength(1)
  })

  it('leaves an open choice to the browser and sends nothing', async () => {
    answers['/storage-profiles'] = () =>
      jsonResponse(['fast', 'slow'].map((id) => ({ id, displayName: id })))
    await open(path)
    await complete()
    expect(button(create).disabled).toBe(false)
    expect(invalid()).toContain('Storage profile')
    await submit(create)
    expect(sent).toEqual([])
  })

  it('does not send a scope that is no longer offered', async () => {
    const scope = (id: string, isDefault: boolean) => ({
      id,
      resourceGroupId: 'group',
      name: id,
      isDefault,
      lifecycle: 'active',
    })
    answers['/isolation-scopes'] = () => jsonResponse([scope('main', true), scope('other', false)])
    await open(path)
    await complete()
    await moreSettings()
    await select('Isolation scope', 'other')
    answers['/isolation-scopes'] = () => jsonResponse([scope('main', true)])
    await refresh()
    await vi.waitFor(() => expect(Object.keys(notes())).toEqual(['Isolation scope']))
    expect(invalid()).toContain('Isolation scope')
    await submit(create)
    expect(sent).toEqual([])
  })
})

describe('other requirements', () => {
  const path = '/redis/new'

  it('asks for the choice that has no default', async () => {
    answers['/storage-profiles'] = () =>
      jsonResponse(['fast', 'slow'].map((id) => ({ id, displayName: id })))
    await open('/postgres/new')
    expect(notes()).toEqual({ 'Storage profile': 'There is no default. Select one.' })
    expect(button('Create database').disabled).toBe(false)
    await select('Storage profile', 'fast')
    expect(notes()).toEqual({})
  })

  it('still offers the profiles while the scope is missing', async () => {
    answers['/isolation-scopes'] = () => jsonResponse([])
    await open(path)
    expect(field('Storage profile').querySelectorAll('option').length).toBeGreaterThan(1)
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
    await refresh()
    await vi.waitFor(() =>
      expect(notes()).toEqual({
        'Storage profile':
          'The selected storage profile is no longer available. Select another one.',
      }),
    )
    expect(field('Storage profile').querySelector('select')!.value).toBe('')
  })

  it('never replaces a PostgreSQL version that is no longer offered', async () => {
    answers['/supported-versions'] = () => jsonResponse({ from: 15, to: 17 })
    await open('/postgres/new')
    await fill('Name', 'orders')
    await moreSettings()
    await select('Version', '15')
    answers['/supported-versions'] = () => jsonResponse({ from: 16, to: 17 })
    await refresh()
    await vi.waitFor(() =>
      expect(notes()).toEqual({
        Version: 'The selected PostgreSQL version is no longer available. Select another one.',
      }),
    )
    expect(field('Version').querySelector('select')!.value).toBe('')
    expect(invalid()).toEqual(['Version'])
    await submit('Create database')
    expect(sent).toEqual([])

    await select('Version', '16')
    expect(notes()).toEqual({})
    await submit('Create database')
    expect(sent).toMatchObject([{ version: 16 }])
  })

  describe('an existing PostgreSQL cluster for SeaweedFS', () => {
    const openWithClusters = async (clusters: unknown[]) => {
      answers['/managed-database-candidates'] = () => jsonResponse(clusters)
      await open('/seaweedfs/new')
      await act(async () =>
        container.querySelector<HTMLInputElement>('[value=Replicated]')!.click(),
      )
      await moreSettings()
      await select('Metadata of the files', 'existing')
    }

    it.each([
      ['with', ['pole/seaweedfs.write', 'pole/postgres.write'], '/postgres/new'],
      ['without', ['pole/seaweedfs.write'], undefined],
    ])('links the creation of a database only %s the permission', async (_, granted, href) => {
      const access = accessFor('alpha', 'Viewer')
      overrideTenantAccess('alpha', {
        ...access,
        resourceGroups: { ...access.resourceGroups, groups: { group: granted } },
      })
      await openWithClusters([])
      await vi.waitFor(() => expect(Object.keys(notes())).toEqual(['PostgreSQL cluster']))
      expect(link('create a database')).toBe(href)
    })
  })

  it('names a PostgreSQL version list that could not be loaded', async () => {
    answers['/supported-versions'] = refused
    await open('/postgres/new')
    expect(notes()).toEqual({
      Version: expect.stringMatching(
        /^PostgreSQL versions could not be loaded\. .*[.!?] Use “Refresh choices” to try again\.$/,
      ),
    })
    expect(button('Create database').disabled).toBe(true)
  })
})
