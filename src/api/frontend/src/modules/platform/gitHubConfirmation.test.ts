// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { beforeEach, expect, it, vi } from 'vitest'

const address = '/integrations?github=confirm'

beforeEach(() => {
  vi.resetModules()
  sessionStorage.clear()
  window.history.replaceState(null, '', '/')
})

it('takes the token out of the address and keeps it for the return from a sign-in', async () => {
  window.history.replaceState(null, '', `${address}#github-confirmation=private-token`)
  const linked = await import('./gitHubConfirmation')
  expect(linked.hasGitHubConfirmation()).toBe(true)
  expect(window.location.href).toBe(`${window.location.origin}${address}`)

  vi.resetModules()
  window.history.replaceState(null, '', `${address}#state=oidc-state&code=oidc-code`)
  const returned = await import('./gitHubConfirmation')
  const send = vi.fn().mockResolvedValue('connection-1')
  await expect(returned.confirmGitHubSetup('alpha', send)).resolves.toBe('connection-1')
  expect(send).toHaveBeenCalledExactlyOnceWith('private-token')
  expect(window.location.hash).toContain('oidc-code')
})

it('takes the token out of an address with a doubled slash', async () => {
  window.history.replaceState(
    null,
    '',
    `${window.location.origin}/${address}#github-confirmation=t`,
  )
  const { hasGitHubConfirmation } = await import('./gitHubConfirmation')
  expect(hasGitHubConfirmation()).toBe(true)
  expect(window.location.hash).toBe('')
})

it('spends the token once and shares the running request only within its scope', async () => {
  window.history.replaceState(null, '', `${address}#github-confirmation=private-token`)
  const { confirmGitHubSetup, hasGitHubConfirmation } = await import('./gitHubConfirmation')
  let finish!: (connectionId: string) => void
  const send = vi.fn(() => new Promise<string>((resolve) => (finish = resolve)))

  const first = confirmGitHubSetup('alpha', send)
  expect(confirmGitHubSetup('alpha', send)).toBe(first)
  expect(confirmGitHubSetup('beta', send)).toBeNull()
  expect(sessionStorage.length).toBe(0)
  expect(hasGitHubConfirmation()).toBe(false)
  finish('connection-1')
  await expect(first).resolves.toBe('connection-1')

  expect(confirmGitHubSetup('alpha', send)).toBeNull()
  expect(send).toHaveBeenCalledOnce()
})

it('drops an unsent token when a later setup returns with an error', async () => {
  sessionStorage.setItem('pole.github.confirmation-handoff', 'older-token')
  window.history.replaceState(null, '', '/integrations?github=error&reason=not-configured')
  const { hasGitHubConfirmation } = await import('./gitHubConfirmation')
  expect(hasGitHubConfirmation()).toBe(false)
  expect(sessionStorage.length).toBe(0)
})

it('has nothing to confirm on an ordinary visit', async () => {
  window.history.replaceState(null, '', '/integrations#source')
  const { confirmGitHubSetup, hasGitHubConfirmation } = await import('./gitHubConfirmation')
  expect(hasGitHubConfirmation()).toBe(false)
  expect(confirmGitHubSetup('alpha', vi.fn())).toBeNull()
  expect(window.location.hash).toBe('#source')
})
