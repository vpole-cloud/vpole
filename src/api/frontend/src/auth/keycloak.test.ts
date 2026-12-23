// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

// These tests run the real keycloak-js, because they cover how it behaves after the start.
const token = (claims: object) =>
  ['e30', btoa(JSON.stringify(claims)), 'signature'].join('.').replaceAll('=', '')
const tokens = () => {
  const claims = { sub: 'user-ada', exp: Math.floor(Date.now() / 1000) + 3600 }
  return { access_token: token(claims), refresh_token: token(claims), id_token: token(claims) }
}
const login = vi.fn(async () => {})
const adapter = {
  login,
  logout: async () => {},
  register: async () => {},
  accountManagement: async () => {},
  redirectUri: () => window.location.href,
}
const start = async () => {
  const { default: keycloak } = await import('./keycloak')
  const { access_token, refresh_token } = tokens()
  const options = {
    onLoad: 'login-required' as const,
    checkLoginIframe: false,
    adapter,
    token: access_token,
    refreshToken: refresh_token,
  }
  return { keycloak, options }
}
const answer = vi.fn<() => Response>()
beforeEach(() => {
  vi.resetModules()
  login.mockClear()
  answer.mockReset().mockImplementation(() => Response.json(tokens()))
  vi.stubGlobal('fetch', async () => answer())
})
afterEach(() => vi.unstubAllGlobals())

it('starts once when StrictMode mounts the provider twice', async () => {
  const { keycloak, options } = await start()
  await expect(Promise.all([keycloak.init(options), keycloak.init(options)])).resolves.toEqual([
    true,
    true,
  ])
  expect(answer).toHaveBeenCalledTimes(1)
})

it('does not open sign-in by itself when the provider ends the session', async () => {
  const { keycloak, options } = await start()
  await keycloak.init(options)
  const ended = vi.fn()
  keycloak.onAuthLogout = ended
  answer.mockImplementation(() => new Response(null, { status: 400 }))

  await expect(keycloak.updateToken(-1)).rejects.toThrow()

  await vi.waitFor(() => expect(ended).toHaveBeenCalledTimes(1))
  // The client would open sign-in right after it reports the end.
  await new Promise((resolve) => setTimeout(resolve))
  expect(keycloak.authenticated).toBe(false)
  expect(login).not.toHaveBeenCalled()
})
