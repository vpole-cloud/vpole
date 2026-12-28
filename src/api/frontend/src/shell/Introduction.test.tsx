// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { appRegistry } from '../modules'
import { inMenu } from '../test/inMenu'
import { AppShell } from './AppShell'
import type { AppView } from './contracts'
import { introductionSteps, useIntroductionStart } from './introductionSteps'
import { createAppRegistry } from './moduleRegistry'
import { useUnsavedChanges } from './useUnsavedChanges'

/** A page with the offer and a form, whose text is lost when the page is built again. */
function HomePage() {
  const introduction = useIntroductionStart()
  const [name, setName] = useState('')
  useUnsavedChanges(name !== '', 'the form')
  return (
    <>
      <input aria-label="Name" value={name} onChange={(event) => setName(event.target.value)} />
      {introduction?.offered && (
        <>
          <button onClick={introduction.start}>Start</button>
          <button onClick={introduction.refuse}>Not now</button>
        </>
      )}
      {introduction && <button onClick={introduction.start}>Again</button>}
    </>
  )
}
const view = (id: string, path: string, place: Partial<AppView> = {}): AppView => ({
  id,
  label: id,
  path,
  navigation: inMenu,
  component: HomePage,
  access: 'tenant',
  ...place,
})
const home = view('overview', '/')
const groups = view('resource-groups', '/resource-groups')
const guide = view('guide', '/guide', {
  navigation: { topBar: true, icon: () => null },
  access: 'authenticated',
})
const everything = [home, groups, guide]

let container: HTMLDivElement
let root: Root
const show = (views = everything, userId = 'ada', tenantId: string | null = 'alpha') => {
  const active = tenantId
    ? { id: tenantId, name: tenantId, role: 'Viewer' as const, isDefault: true }
    : null
  return act(async () =>
    root.render(
      <AppShell
        registry={createAppRegistry([{ id: 'test', views }])}
        auth={{ userId, isPlatformAdmin: false, logout: vi.fn() }}
        api={{ baseUrl: '/api' }}
        tenants={{
          items: active ? [active] : [],
          activeTenant: active,
          activeTenantId: active?.id ?? '',
          status: 'success',
          error: '',
          selectTenant: vi.fn(),
          none: active ? undefined : { check: async () => [], failure: '' },
        }}
      />,
    ),
  )
}
const button = (label: string) =>
  [...container.querySelectorAll('button')].find((node) => node.textContent === label)
const press = async (label: string) => {
  const target = button(label)!
  target.focus()
  await act(async () => target.click())
}
const dialog = () => container.querySelector('dialog.introduction')
const announced = () => dialog()?.querySelector('[aria-live="polite"]')?.textContent
const escape = () =>
  act(async () => {
    dialog()!.dispatchEvent(new Event('cancel', { cancelable: true }))
  })

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = true
      },
    },
    close: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = false
      },
    },
  })
  localStorage.clear()
  window.history.replaceState({}, '', '/')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.restoreAllMocks()
})

it('goes through the steps in order and back, with the focus on Next', async () => {
  await show()
  expect(dialog()).toBeNull()
  await press('Start')
  expect(dialog()!.getAttribute('aria-label')).toBe('How the console works')
  for (const [index, { title, text }] of introductionSteps.entries()) {
    const last = index === introductionSteps.length - 1
    expect(announced()).toContain(`${index + 1} of 5${title}${text}`)
    expect(document.activeElement?.textContent).toBe(last ? 'Done' : 'Next')
    expect(Boolean(button('Back'))).toBe(index > 0)
    expect(Boolean(button('Skip'))).toBe(!last)
    if (!last) await press('Next')
  }
  while (button('Back')) await press('Back')
  expect(announced()).toContain('1 of 5Tenant')
  expect(document.activeElement).toBe(button('Next'))
})

it('leaves out a step whose element the reader does not have', async () => {
  await show([home, guide])
  await press('Start')
  const seen = [announced()]
  while (button('Next')) {
    await press('Next')
    seen.push(announced())
  }
  expect(seen).toHaveLength(4)
  expect(seen[0]).toContain('1 of 4Tenant')
  expect(seen[2]).toContain('3 of 4Search')
  expect(seen.join()).not.toContain('Resource groups')
})

it('names only views that the console has', () => {
  const views = introductionSteps.flatMap(({ part }) =>
    part.startsWith('view-') ? [part.slice('view-'.length)] : [],
  )
  expect(views).toHaveLength(2)
  expect(appRegistry.views.map(({ id }) => id)).toEqual(expect.arrayContaining(views))
})

it.each(['Skip', 'Escape'])(
  '%s closes it, remembers nothing and returns the focus',
  async (way) => {
    await show()
    await press('Start')
    await press('Next')
    await (way === 'Skip' ? press('Skip') : escape())
    expect(dialog()).toBeNull()
    expect(document.activeElement).toBe(button('Start'))
    expect(localStorage.getItem('pole.introduction.ada')).toBeNull()
    // It starts from the beginning again.
    await press('Start')
    expect(announced()).toContain('1 of 5')
  },
)

it.each(['Not now', 'Done'])('%s hides the offer for this user only', async (way) => {
  await show()
  if (way === 'Done') {
    await press('Start')
    while (button('Next')) await press('Next')
  }
  await press(way)
  expect(dialog()).toBeNull()
  expect(button('Start')).toBeUndefined()
  // The button with the focus is gone, so the page gets it.
  expect(document.activeElement?.id).toBe('app-content')

  await show(everything, 'grace')
  expect(button('Start')).toBeDefined()
  // As after a reload.
  await act(async () => root.unmount())
  root = createRoot(container)
  await show()
  expect(button('Start')).toBeUndefined()
  await press('Again')
  expect(announced()).toContain('1 of 5')
})

it('keeps the answer until a reload when the browser stores nothing', async () => {
  vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
    throw new Error('Storage is disabled.')
  })
  vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
    throw new Error('Storage is disabled.')
  })
  await show()
  await press('Not now')
  expect(button('Start')).toBeUndefined()
})

it('is not offered without a tenant', async () => {
  window.history.replaceState({}, '', '/guide')
  await show(everything, 'ada', null)
  expect(container.querySelector('input')).not.toBeNull()
  expect(button('Start')).toBeUndefined()
  expect(button('Again')).toBeUndefined()
})

it('closes when the tenant changes, and does not come back with the first one', async () => {
  await show()
  await press('Start')
  await show(everything, 'ada', 'beta')
  expect(dialog()).toBeNull()
  await show()
  expect(dialog()).toBeNull()
})

it('keeps an unsaved form, which still asks before it is left', async () => {
  await show()
  const input = container.querySelector('input')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, 'shop')
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await press('Start')
  while (button('Next')) await press('Next')
  await press('Done')
  expect(container.querySelector('input')).toBe(input)
  expect(input.value).toBe('shop')
  await act(async () => container.querySelector<HTMLElement>('a[href="/resource-groups"]')!.click())
  expect(container.textContent).toContain('Your changes in the form will be lost.')
  expect(window.location.pathname).toBe('/')
})

it('does not open search above the introduction', async () => {
  await show()
  await press('Start')
  await act(async () => {
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true }))
  })
  expect(container.querySelector('.search-palette')).toBeNull()
})
