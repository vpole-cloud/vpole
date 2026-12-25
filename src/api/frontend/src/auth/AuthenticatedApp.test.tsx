// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const { client } = vi.hoisted(() => ({
  client: {
    init: vi.fn<(...args: unknown[]) => Promise<boolean>>(),
    authenticated: true,
    token: 'test-access-token',
    idToken: 'test-id-token',
    refreshToken: 'test-refresh-token',
    onReady: undefined as ((authenticated: boolean) => void) | undefined,
    onAuthSuccess: undefined as (() => void) | undefined,
    onAuthRefreshSuccess: undefined as (() => void) | undefined,
  },
}))
vi.mock('./keycloak', () => ({ default: client }))
vi.mock('../App', () => ({
  default: ({ signInUnavailable }: { signInUnavailable: boolean }) => (
    <input
      aria-label="Workspace draft"
      defaultValue="saved"
      data-sign-in-unavailable={signInUnavailable}
    />
  ),
}))
import { AuthenticatedApp } from './AuthenticatedApp'

const renderAt = async (path: string) => {
  window.history.replaceState(null, '', path)
  // The start mode belongs to the document, so each path needs a fresh module.
  vi.resetModules()
  const { AuthenticatedApp: Fresh } = await import('./AuthenticatedApp')
  await act(async () => root.render(<Fresh />))
}

let root: Root
let container: HTMLDivElement
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  window.history.replaceState(null, '', '/')
  client.init.mockReset().mockImplementation(async () => {
    client.onReady?.(true)
    client.onAuthSuccess?.()
    return true
  })
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
})
it('keeps identity initialization and workspace drafts stable across navigation and token renewal', async () => {
  await act(async () => root.render(<AuthenticatedApp />))
  expect(client.init).toHaveBeenCalledTimes(1)
  expect(client.init.mock.calls[0][0]).not.toHaveProperty('redirectUri')
  const draft = container.querySelector('input')!
  draft.value = 'unsaved configuration'
  window.history.replaceState(null, '', '/web-services/service')
  await act(async () => client.onAuthRefreshSuccess?.())
  expect(client.init).toHaveBeenCalledTimes(1)
  expect(container.querySelector('input')).toBe(draft)
  expect(container.querySelector('input')?.value).toBe('unsaved configuration')
})

it.each([
  ['/', 'login-required'],
  ['/gitops', 'login-required'],
  ['/invitations', 'check-sso'],
])('starts %s with %s', async (path, onLoad) => {
  await renderAt(path)
  expect(client.init.mock.calls[0][0]).toMatchObject({ onLoad })
})

it('shows the signed-out page without starting the identity client', async () => {
  await renderAt('/signed-out')
  expect(client.init).not.toHaveBeenCalled()
  expect(container.textContent).toContain('You are signed out')
  expect(container.querySelector('a')?.getAttribute('href')).toBe('/')
})

it('replaces the console with an error when the identity client cannot start', async () => {
  client.init.mockRejectedValue(new Error('unreachable'))
  await renderAt('/gitops')
  expect(container.querySelector('[role="alert"]')?.textContent).toContain('Sign-in is unavailable')
  expect(container.querySelector('input')).toBeNull()
})

it('keeps the invitation page, which learns that the identity client cannot start', async () => {
  client.init.mockRejectedValue(new Error('unreachable'))
  await renderAt('/invitations')
  expect(container.querySelector('[role="alert"]')).toBeNull()
  expect(container.querySelector('input')?.dataset.signInUnavailable).toBe('true')
})
