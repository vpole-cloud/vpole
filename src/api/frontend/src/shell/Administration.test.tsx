// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, StrictMode } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createRoot, type Root } from 'react-dom/client'
import { appRegistry } from '../modules'
import { inAdministrationMenu, inMenu } from '../test/inMenu'
import type { Tenant } from '../types'
import { ResourceNotFound } from '../ui/ResourcePage'
import { AppShell } from './AppShell'
import type { AppView } from './contracts'
import { createAppRegistry } from './moduleRegistry'
import { useUnsavedChanges } from './useUnsavedChanges'

const view = (id: string, path: string, over: Partial<AppView> = {}): AppView => ({
  id,
  label: id,
  path,
  navigation: inMenu,
  component: () => <p>{`Page ${id}`}</p>,
  access: 'tenant',
  ...over,
})
function Draft() {
  useUnsavedChanges(true, 'a draft')
  return <p>Page disks</p>
}
const registry = createAppRegistry([
  {
    id: 'test',
    views: [
      view('Overview', '/'),
      view('Databases', '/databases', {
        pages: {
          resource: {
            component: ({ id }) =>
              id === 'gone' ? (
                <ResourceNotFound
                  kind="database"
                  parent={{ label: 'databases', href: '/databases' }}
                />
              ) : (
                <p>{`Database ${id}`}</p>
              ),
            sections: [{ id: 'overview', label: 'Overview' }],
          },
        },
      }),
      view('Guide', '/guide', {
        access: 'authenticated',
        navigation: { topBar: true, icon: () => null },
      }),
      view('Profiles', '/admin/profiles', { access: 'platform', navigation: inAdministrationMenu }),
      view('Disks', '/admin/disks', {
        access: 'platform',
        navigation: inAdministrationMenu,
        component: Draft,
      }),
    ],
  },
])

const tenant = (id: string): Tenant => ({ id, name: id, role: 'Owner', isDefault: true })
const member = (id: string) => ({
  items: [tenant(id)],
  activeTenant: tenant(id),
  activeTenantId: id,
  status: 'success' as const,
  error: '',
  selectTenant: vi.fn(),
})
const none = {
  ...member('Alpha'),
  items: [],
  activeTenant: null,
  activeTenantId: '',
  none: { check: vi.fn(async () => []), failure: '' },
}

let container: HTMLDivElement
let root: Root
const fetchMock = vi.fn(() => new Promise<Response>(() => {}))
const link = (label: string) =>
  [...container.querySelectorAll('a')].find((node) => node.textContent === label)
const follow = (label: string) => act(async () => link(label)!.click())
const address = () => window.location.pathname + window.location.search
const show = (
  tenants: Parameters<typeof AppShell>[0]['tenants'],
  { admin = true, userId = 'ada', views = registry } = {},
) =>
  act(async () =>
    root.render(
      <StrictMode>
        <AppShell
          registry={views}
          auth={{ userId, isPlatformAdmin: admin, logout: vi.fn() }}
          api={{ baseUrl: '/api' }}
          tenants={tenants}
        />
      </StrictMode>,
    ),
  )
/** What a reload does: the page starts again, and only the storage of the tab stays. */
const reload = async () => {
  await act(async () => root.unmount())
  root = createRoot(container)
}

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  vi.stubGlobal('fetch', fetchMock)
  fetchMock.mockClear()
  HTMLDialogElement.prototype.showModal ??= () => {}
  HTMLDialogElement.prototype.close ??= () => {}
  localStorage.clear()
  sessionStorage.clear()
  window.history.replaceState({}, '', '/')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.unstubAllGlobals()
})

describe('the way into the area and back', () => {
  it('replaces the menu of the tenant and returns to its page with the filters', async () => {
    window.history.replaceState({}, '', '/databases?search=orders&page=2')
    await show(member('Alpha'))
    expect(link('Profiles')).toBeUndefined()

    await follow('Administration')
    expect(address()).toBe('/admin/profiles')
    expect(container.textContent).toContain('Page Profiles')
    expect(link('Databases')).toBeUndefined()
    expect(document.title).toBe('Profiles · Administration · vPole')

    await reload()
    await show(member('Alpha'))
    await follow('← Back to Alpha')
    expect(address()).toBe('/databases?search=orders&page=2')
    expect(link('Databases')).toBeDefined()
  })

  it('never leads another tenant or another user to a remembered page', async () => {
    window.history.replaceState({}, '', '/databases/orders')
    await show(member('Alpha'))
    await follow('Administration')

    await show(member('Beta'))
    expect(link('← Back to Beta')!.getAttribute('href')).toBe('/')
    await show(member('Alpha'))
    expect(link('← Back to Alpha')!.getAttribute('href')).toBe('/databases/orders')
    await show(member('Alpha'), { userId: 'grace' })
    expect(link('← Back to Alpha')!.getAttribute('href')).toBe('/')
  })

  it('keeps the page in the browser only while the area is open for the same tenant', async () => {
    const kept = () => Object.values({ ...sessionStorage, ...localStorage }).join()
    window.history.replaceState({}, '', '/databases/orders')
    await show(member('Alpha'))
    expect(kept()).not.toContain('orders')

    await follow('Administration')
    expect(kept()).toContain('/databases/orders')
    await show(member('Beta'))
    expect(kept()).not.toContain('orders')

    await show(member('Alpha'))
    expect(kept()).toContain('/databases/orders')
    await follow('← Back to Alpha')
    expect(address()).toBe('/databases/orders')
    expect(kept()).not.toContain('orders')

    // The last tenant can also be taken away while the area is open.
    await follow('Administration')
    expect(kept()).toContain('/databases/orders')
    await show(none)
    expect(kept()).not.toContain('orders')
  })

  it.each(['/admin/profiles', '/gone-page', 'https://example.test/gone-page'])(
    'opens the overview instead of the stored address %s',
    async (stored) => {
      sessionStorage.setItem(
        'pole.tenantPage',
        JSON.stringify({ owner: 'ada:Alpha', address: stored }),
      )
      window.history.replaceState({}, '', '/admin/profiles')
      await show(member('Alpha'))
      expect(link('← Back to Alpha')!.getAttribute('href')).toBe('/')
    },
  )

  it('leads to the list when the remembered resource is gone, but only on the way back', async () => {
    window.history.replaceState({}, '', '/databases/gone')
    await show(member('Alpha'))
    expect(container.textContent).toContain('This database was not found in Alpha')

    await follow('Administration')
    await follow('← Back to Alpha')
    expect(address()).toBe('/databases')
    expect(container.textContent).toContain('Page Databases')

    // A later visit to the same address is not the way back any more.
    await act(async () => {
      window.history.pushState({}, '', '/databases/gone')
      window.dispatchEvent(new PopStateEvent('popstate'))
    })
    expect(container.textContent).toContain('This database was not found in Alpha')
  })

  it('asks about unsaved changes before it leaves the area', async () => {
    window.history.replaceState({}, '', '/admin/disks')
    await show(member('Alpha'))
    await follow('← Back to Alpha')
    expect(address()).toBe('/admin/disks')
    expect(container.querySelector('dialog')?.textContent).toContain('Discard unsaved changes?')
  })
})

describe('an administrator without a tenant', () => {
  it('starts in the area, with neither a way back nor the search', async () => {
    await show(none)
    expect(address()).toBe('/admin/profiles')
    expect(container.textContent).toContain('Page Profiles')
    expect(container.textContent).not.toContain('Back to')
    expect(container.querySelector('.app-shell__search')).toBeNull()
  })

  it('keeps the menu of the area beside the Guide', async () => {
    window.history.replaceState({}, '', '/guide')
    await show(none)
    expect(link('Profiles')).toBeDefined()
    expect(link('Administration')).toBeUndefined()
  })

  it('leaves the page without a tenant to everybody else', async () => {
    await show(none, { admin: false })
    expect(address()).toBe('/')
    expect(container.querySelector('h1')?.textContent).toBe('You have no tenant yet')
  })
})

describe('a reader without the platform role', () => {
  const area = appRegistry.views.filter(({ access }) => access === 'platform')

  it.each(area.map(({ path }) => path))('sees only the explanation at %s', async (path) => {
    for (const tenants of [member('Alpha'), none]) {
      window.history.replaceState({}, '', path)
      await show(tenants, { admin: false, views: appRegistry })
      expect(document.getElementById('app-content')!.textContent).toBe(
        'This page needs a platform administrator.Your account does not have this role.Open overview',
      )
      expect(container.querySelector('a[href^="/admin/"]')).toBeNull()
    }
    expect(fetchMock.mock.calls.flat().filter((url) => String(url).includes('/platform/'))).toEqual(
      [],
    )
  })

  it('loses the page as soon as the role is taken away', async () => {
    window.history.replaceState({}, '', '/admin/profiles')
    await show(member('Alpha'))
    expect(container.textContent).toContain('Page Profiles')
    await show(member('Alpha'), { admin: false })
    expect(container.textContent).not.toContain('Page Profiles')
  })
})

it.each<[string, Partial<AppView>]>([
  ['an area address without the area access', { path: '/admin/x' }],
  ['the area access at another address', { access: 'platform', navigation: inAdministrationMenu }],
  ['the area access in the menu of a tenant', { path: '/admin/x', access: 'platform' }],
])('refuses a view with %s', (_, over) => {
  expect(() => createAppRegistry([{ id: 'x', views: [view('x', '/x', over)] }])).toThrow(
    /same area/,
  )
})
