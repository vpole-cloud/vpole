// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { fetchTenants } from '../api'
import { useTenants } from '../hooks/useTenants'
import { createTestApp } from '../test/TestApp'
import type { Tenant } from '../types'
import { storeTabTenant, takeReturnedTenant } from './tabTenant'

vi.mock('../api', () => ({ fetchTenants: vi.fn() }))
const alpha: Tenant = { id: 'alpha', name: 'Alpha', role: 'Owner', isDefault: true }
const beta: Tenant = { id: 'beta', name: 'Beta', role: 'Viewer', isDefault: false }
const tabKey = 'pole.tabTenant.user'
const defaultKey = 'pole.activeTenantId'
let root: Root
let state!: ReturnType<typeof useTenants>
function Probe() {
  const value = useTenants('api', 'token', true, 'user')
  useLayoutEffect(() => {
    state = value
  })
  return null
}
const render = () => act(async () => root.render(<Probe />))
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  sessionStorage.clear()
  localStorage.clear()
  window.history.replaceState(null, '', '/')
  vi.mocked(fetchTenants).mockResolvedValue([beta, alpha])
  root = createTestApp().root
})
afterEach(async () => act(async () => root.unmount()))

it('starts a new tab in the tenant of the tab used last', async () => {
  localStorage.setItem(defaultKey, 'beta')
  await render()
  expect(state.activeTenant).toEqual(beta)
  expect(sessionStorage.getItem(tabKey)).toBe('beta')
})

it('falls back to the default tenant when the user left the tenant used last', async () => {
  localStorage.setItem(defaultKey, 'left')
  await render()
  expect(state.activeTenant).toEqual(alpha)
})

it('keeps the tenant of the tab and reports it when the user lost access to it', async () => {
  sessionStorage.setItem(tabKey, 'left')
  localStorage.setItem(defaultKey, 'beta')
  await render()
  expect(state.activeTenantId).toBe('left')
  expect(state.activeTenant).toBeNull()
  expect(localStorage.getItem(defaultKey)).toBe('beta')
})

it('prefers its own tenant to the default, and makes it the default when it is used again', async () => {
  sessionStorage.setItem(tabKey, 'alpha')
  await render()
  localStorage.setItem(defaultKey, 'beta')
  expect(state.activeTenant).toEqual(alpha)
  await act(async () => window.dispatchEvent(new Event('focus')))
  expect(localStorage.getItem(defaultKey)).toBe('alpha')
})

it('stores a selected tenant for the tab and for the next one', async () => {
  await render()
  await act(async () => state.selectTenant('beta'))
  expect(state.activeTenant).toEqual(beta)
  expect(sessionStorage.getItem(tabKey)).toBe('beta')
  expect(localStorage.getItem(defaultKey)).toBe('beta')
})

it('takes the tenant from a GitHub return and removes it from the address', () => {
  window.history.replaceState(null, '', '/integrations/connect?github=choose&tenant=beta#fragment')
  takeReturnedTenant('user')
  expect(sessionStorage.getItem(tabKey)).toBe('beta')
  expect(window.location.href).toBe(
    `${window.location.origin}/integrations/connect?github=choose#fragment`,
  )
})

it.each([
  '/integrations/connect?tenant=beta',
  '/postgres?tenant=beta&github=choose',
  '/?tenant=beta',
])('does not take a tenant from %s', (address) => {
  window.history.replaceState(null, '', address)
  storeTabTenant('user', 'alpha')
  takeReturnedTenant('user')
  expect(sessionStorage.getItem(tabKey)).toBe('alpha')
})
