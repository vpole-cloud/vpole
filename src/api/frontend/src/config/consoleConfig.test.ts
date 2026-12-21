// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom

import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { consoleConfig } from './consoleConfig'

beforeEach(() => {
  vi.stubEnv('VITE_API_BASE_URL', 'http://build-api')
  vi.stubEnv('VITE_KEYCLOAK_URL', 'http://build-keycloak')
  vi.stubEnv('VITE_KEYCLOAK_REALM', 'build-realm')
  vi.stubEnv('VITE_KEYCLOAK_CLIENT_ID', 'build-client')
  vi.stubEnv('VITE_REALTIME_ENABLED', 'true')
})

afterEach(() => {
  delete window.__VPOLE_CONFIG__
  vi.unstubAllEnvs()
})

it('uses the build-time variables when /config.js sets nothing', () => {
  window.__VPOLE_CONFIG__ = {}

  expect(consoleConfig()).toEqual({
    apiBaseUrl: 'http://build-api',
    keycloakUrl: 'http://build-keycloak',
    keycloakRealm: 'build-realm',
    keycloakClientId: 'build-client',
    realtimeEnabled: true,
  })
})

it('prefers the runtime values written by the console image', () => {
  window.__VPOLE_CONFIG__ = {
    apiBaseUrl: 'https://vpole.example',
    keycloakUrl: 'https://auth.vpole.example',
    keycloakRealm: 'runtime-realm',
    keycloakClientId: 'runtime-client',
    realtimeEnabled: 'false',
  }

  expect(consoleConfig()).toEqual({
    apiBaseUrl: 'https://vpole.example',
    keycloakUrl: 'https://auth.vpole.example',
    keycloakRealm: 'runtime-realm',
    keycloakClientId: 'runtime-client',
    realtimeEnabled: false,
  })
})

it('keeps an empty runtime API origin, which means the console origin', () => {
  window.__VPOLE_CONFIG__ = { apiBaseUrl: '' }

  expect(consoleConfig().apiBaseUrl).toBe('')
})

it('treats a missing realtime setting as enabled', () => {
  vi.stubEnv('VITE_REALTIME_ENABLED', undefined)

  expect(consoleConfig().realtimeEnabled).toBe(true)
})
