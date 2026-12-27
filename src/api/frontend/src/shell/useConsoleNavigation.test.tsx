// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../test/inMenu'
import { chooseTenantInMenu } from '../test/tenantMenu'
import { act, useState } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { useTenants } from '../hooks/useTenants'
import { createTestApp } from '../test/TestApp'
import type { Tenant } from '../types'
import { AppShell } from './AppShell'
import { useAppServices } from './AppContext'
import { createAppRegistry } from './moduleRegistry'
import { useUnsavedChanges } from './useUnsavedChanges'

const tenant = (id: string): Tenant => ({ id, name: id, role: 'Owner', isDefault: id === 'alpha' })
const all = [tenant('alpha'), tenant('beta')]

function List() {
  const { navigation, tenant: current } = useAppServices()
  return (
    <>
      <p>List of {current.active?.id}</p>
      <a href={navigation.href('items', 'a')}>Item a</a>
      <a href={navigation.href('items', 'b')}>Item b</a>
    </>
  )
}
function Item({ id, section, item }: { id: string; section: string; item?: string }) {
  const { navigation, tenant: current } = useAppServices()
  const [draft, setDraft] = useState('')
  const [setFirstSearch] = useState(() => navigation.setSearch)
  useUnsavedChanges(Boolean(draft), `Item ${id}`)
  return (
    <>
      <p>
        Item {id} / {section}
        {item && ` (${item})`} / {current.active?.id} / draft:{draft}
      </p>
      <button onClick={() => setDraft('typed')}>Edit</button>
      <a href={navigation.href('items', id, 'settings')}>Settings</a>
      <a href={navigation.href('items', id, 'runs', 'run-1')}>Run 1</a>
      <a href={navigation.href('items', 'b')}>Next item</a>
      <a href="#details">Details</a>
      <a href="/items/a/history">History</a>
      <button onClick={() => setFirstSearch(new URLSearchParams('page=2'))}>Filter</button>
      <button onClick={() => current.openPageIn('beta')}>Look in beta</button>
      <button
        onClick={() =>
          navigation.openResource(
            { resourceTypeId: 'test/item', resourceId: 'b' },
            { replace: true },
          )
        }
      >
        Saved
      </button>
    </>
  )
}
const registry = createAppRegistry([
  {
    id: 'items',
    views: [
      {
        id: 'items',
        label: 'Items',
        path: '/items',
        navigation: inMenu,
        component: List,
        pages: {
          new: () => <p>New item</p>,
          resource: {
            component: Item,
            sections: [
              { id: 'overview', label: 'Overview' },
              { id: 'settings', label: 'Settings' },
              { id: 'runs', label: 'Runs', items: true },
            ],
            moved: (section, fragment) =>
              section === 'history'
                ? { section: 'runs', ...(fragment && { item: fragment }) }
                : undefined,
          },
        },
        access: 'tenant',
      },
    ],
    resourceTypes: [{ id: 'test/item', label: 'Item', viewId: 'items' }],
  },
])

let root: Root
let container: HTMLDivElement
const main = () => container.querySelector('main')!.textContent
const click = (label: string, init: MouseEventInit = {}) =>
  act(async () => {
    const target = [...container.querySelectorAll('a, button')].find(
      (node) => node.textContent === label,
    )!
    target.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, ...init }))
  })
const travel = (delta: number) =>
  act(async () => {
    const moved = new Promise((resolve) =>
      window.addEventListener('popstate', () => setTimeout(resolve), { once: true }),
    )
    window.history.go(delta)
    await moved
  })
function Console({ onSelect }: { onSelect: (id: string) => void }) {
  const [id, setId] = useState('alpha')
  const selectTenant: ReturnType<typeof useTenants>['selectTenant'] = (next) => {
    onSelect(String(next))
    setId(next)
  }
  return (
    <AppShell
      registry={registry}
      auth={{ userId: 'user', isPlatformAdmin: false, logout: () => {} }}
      api={{ baseUrl: '/api' }}
      tenants={{
        items: all,
        activeTenant: tenant(id),
        activeTenantId: id,
        status: 'success',
        error: '',
        selectTenant,
      }}
    />
  )
}
const selected = vi.fn()
const open = async (path: string) => {
  window.history.replaceState(null, '', path)
  await act(async () => root.render(<Console onSelect={selected} />))
}

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  Object.assign(HTMLDialogElement.prototype, {
    showModal(this: HTMLDialogElement) {
      this.open = true
    },
    close(this: HTMLDialogElement) {
      this.open = false
    },
  })
  selected.mockReset()
  ;({ root, container } = createTestApp())
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.restoreAllMocks()
})

it('renders the list, creation and resource pages of a view', async () => {
  await open('/items/new')
  expect(main()).toContain('New item')
  await click('Items')
  expect(main()).toContain('List of alpha')
  await click('Item a')
  expect(main()).toContain('Item a / overview')
  expect(window.location.pathname).toBe('/items/a')
})

it('keeps a draft between sections and asks before another resource', async () => {
  await open('/items/a')
  await click('Edit')
  await click('Settings')
  expect(main()).toContain('Item a / settings / alpha / draft:typed')
  await click('Next item')
  expect(container.querySelector('dialog')?.textContent).toContain('Your changes in Item a')
  await click('Cancel')
  expect(window.location.pathname).toBe('/items/a/settings')
  expect(main()).toContain('draft:typed')
  await click('Next item')
  await click('Discard and continue')
  expect(main()).toContain('Item b / overview / alpha / draft:')
  expect(main()).not.toContain('typed')
})

it('gives an entry of a section its own page of the same resource', async () => {
  await open('/items/a')
  await click('Edit')
  await click('Run 1')
  expect(window.location.pathname).toBe('/items/a/runs/run-1')
  expect(main()).toContain('Item a / runs (run-1) / alpha / draft:typed')
  await travel(-1)
  expect(main()).toContain('Item a / overview / alpha / draft:typed')
  expect(container.querySelector('dialog')).toBeNull()
})

it('opens the new place of a moved section, also from a link, and Back passes the old one', async () => {
  await open('/items/a/history?page=2#run-1')
  expect(main()).toContain('Item a / runs (run-1)')
  expect(window.location.pathname + window.location.search + window.location.hash).toBe(
    '/items/a/runs/run-1?page=2',
  )
  await click('Settings')
  await click('History')
  expect(window.location.pathname).toBe('/items/a/runs')
  expect(main()).toContain('Item a / runs / alpha')
  await travel(-1)
  expect(window.location.pathname).toBe('/items/a/settings')
  await travel(1)
  expect(window.location.pathname).toBe('/items/a/runs')
})

it('asks before Back leaves a resource with a draft, and restores its address', async () => {
  const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
  await open('/items')
  await click('Item b')
  await click('Items')
  await click('Item a')
  await click('Edit')
  await travel(-2)
  await vi.waitFor(() => expect(window.location.pathname).toBe('/items/a'))
  expect(confirm).toHaveBeenCalledTimes(1)
  expect(main()).toContain('Item a / overview / alpha / draft:typed')
  confirm.mockReturnValue(true)
  await travel(-2)
  expect(main()).toContain('Item b / overview / alpha / draft:')
  expect(main()).not.toContain('typed')
})

it('keeps the current section when an earlier render changes the query', async () => {
  await open('/items/a')
  await click('Settings')
  await click('Filter')
  expect(window.location.pathname + window.location.search).toBe('/items/a/settings?page=2')
})

it('replaces the page after an accepted save without asking', async () => {
  await open('/items')
  await click('Item a')
  await click('Edit')
  const entries = window.history.length
  await click('Saved')
  expect(container.querySelector('dialog')).toBeNull()
  expect(window.location.pathname).toBe('/items/b')
  expect(window.history.length).toBe(entries)
})

it.each([{ ctrlKey: true }, { metaKey: true }, { shiftKey: true }, { button: 1 }])(
  'leaves a click with %o to the browser',
  async (init) => {
    await open('/items')
    const browser = vi.fn((event: Event) => event.preventDefault())
    window.addEventListener('click', browser, { once: true })
    await click('Item a', init)
    expect(browser).toHaveBeenCalledTimes(1)
    expect(window.location.pathname).toBe('/items')
  },
)

it('opens the list in a tenant chosen from the menu, and the same page when asked for it', async () => {
  await open('/items/a/settings')
  await chooseTenantInMenu(container, 'beta')
  expect(selected).toHaveBeenLastCalledWith('beta')
  expect(window.location.pathname).toBe('/items')
  expect(main()).toContain('List of beta')
})

it('keeps the address when the page is opened in another tenant', async () => {
  await open('/items/a/settings')
  await click('Look in beta')
  expect(selected).toHaveBeenLastCalledWith('beta')
  expect(window.location.pathname).toBe('/items/a/settings')
  expect(main()).toContain('Item a / settings / beta')
})

it('ignores a tenant in an ordinary address', async () => {
  await open('/items?tenant=beta')
  expect(selected).not.toHaveBeenCalled()
  expect(main()).toContain('List of alpha')
})

it('explains a link to a resource type that no module registers', async () => {
  await open('/unavailable-resource?type=other%2Fthing')
  expect(main()).toContain('This resource provider is unavailable.')
  expect(main()).toContain('other/thing')
})
