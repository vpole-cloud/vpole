// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const session = vi.hoisted(() => ({
  initialized: false,
  keycloak: {
    authenticated: false,
    token: undefined as string | undefined,
    subject: undefined as string | undefined,
    logout: vi.fn(),
  },
}))
vi.mock('@react-keycloak/web', () => ({ useKeycloak: () => session }))
vi.mock('./shell/AppShell', () => ({
  AppShell: ({ auth }: { auth: { logout: () => void } }) => (
    <button onClick={auth.logout}>Log out</button>
  ),
}))
vi.mock('./realtime/enabled', () => ({ realtimeEnabled: () => false }))
vi.mock('./api', async (load) => ({
  ...(await load<typeof import('./api')>()),
  fetchTenants: vi.fn(async () => []),
}))
vi.mock('./auth/signInNavigation', async (load) => ({
  ...(await load<typeof import('./auth/signInNavigation')>()),
  restartSignIn: vi.fn(),
}))
import App from './App'
import { restartSignIn } from './auth/signInNavigation'

let root: Root
let container: HTMLDivElement
const render = () => act(async () => root.render(<App />))
const setSession = (authenticated: boolean) => {
  session.initialized = true
  Object.assign(session.keycloak, {
    authenticated,
    token: authenticated ? 'token' : undefined,
    subject: authenticated ? 'user-ada' : undefined,
  })
}
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  window.history.replaceState(null, '', '/')
  setSession(false)
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.clearAllMocks()
})

it('shows the console only with a session', async () => {
  session.initialized = false
  await render()
  expect(container.textContent).toContain('Starting the console')
  setSession(false)
  await render()
  expect(container.textContent).toContain('Opening sign-in')
  expect(container.textContent).not.toContain('Log out')
  setSession(true)
  await render()
  expect(container.textContent).toBe('Log out')
})

it('waits for the user when a session ends while the console is open', async () => {
  setSession(true)
  await render()
  setSession(false)
  await render()
  expect(container.textContent).toContain('Your session ended')
  expect(restartSignIn).not.toHaveBeenCalled()
  await act(async () => container.querySelector('button')!.click())
  expect(restartSignIn).toHaveBeenCalledTimes(1)
})

it('signs out to the signed-out page', async () => {
  setSession(true)
  await render()
  await act(async () => container.querySelector('button')!.click())
  await vi.waitFor(() =>
    expect(session.keycloak.logout).toHaveBeenCalledWith({
      redirectUri: `${window.location.origin}/signed-out`,
    }),
  )
})
