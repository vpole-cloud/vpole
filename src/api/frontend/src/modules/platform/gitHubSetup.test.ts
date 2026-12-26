// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { beforeEach, expect, it, vi } from 'vitest'

const address = '/integrations/connect?github=choose'

beforeEach(() => {
  vi.resetModules()
  sessionStorage.clear()
  window.history.replaceState(null, '', '/')
})

it('takes the setup out of the address and keeps it for the return from a sign-in', async () => {
  window.history.replaceState(null, '', `${address}#github-setup=private-token&installation=42`)
  const returned = await import('./gitHubSetup')
  const setup = { token: 'private-token', installationId: '42' }
  expect(returned.currentGitHubSetup()).toEqual(setup)
  expect(window.location.href).toBe(`${window.location.origin}${address}`)

  vi.resetModules()
  window.history.replaceState(null, '', `${address}#state=oidc-state&code=oidc-code`)
  const signedIn = await import('./gitHubSetup')
  expect(signedIn.currentGitHubSetup()).toEqual(setup)
  expect(window.location.hash).toContain('oidc-code')
})

it('forgets a finished setup, also after a reload', async () => {
  window.history.replaceState(null, '', `${address}#github-setup=private-token`)
  const { currentGitHubSetup, endGitHubSetup } = await import('./gitHubSetup')
  expect(currentGitHubSetup()).toEqual({ token: 'private-token', installationId: '' })
  endGitHubSetup()
  expect(currentGitHubSetup()).toBeNull()
  expect(sessionStorage.length).toBe(0)

  vi.resetModules()
  expect((await import('./gitHubSetup')).currentGitHubSetup()).toBeNull()
})

it.each(['/integrations/connect?github=error&reason=not-configured', '/integrations#source'])(
  'drops an unfinished setup when a page loads as %s',
  async (other) => {
    sessionStorage.setItem('pole.github.setup-handoff', 'github-setup=older-token')
    window.history.replaceState(null, '', other)
    const { currentGitHubSetup } = await import('./gitHubSetup')
    expect(currentGitHubSetup()).toBeNull()
    expect(sessionStorage.length).toBe(0)
    expect(window.location.href).toBe(`${window.location.origin}${other}`)
  },
)
