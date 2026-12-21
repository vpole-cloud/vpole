// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** Settings the console needs to reach the vPole API and Keycloak. */
export interface ConsoleConfig {
  /** API origin; empty when the API is served from the console's own origin. */
  apiBaseUrl: string
  keycloakUrl: string
  keycloakRealm: string
  keycloakClientId: string
  realtimeEnabled: boolean
}

/** Values `/config.js` may set. All are strings, as the container writes them from its environment. */
export type RuntimeConsoleConfig = Partial<Record<keyof ConsoleConfig, string>>

declare global {
  interface Window {
    __VPOLE_CONFIG__?: RuntimeConsoleConfig
  }
}

const pick = (runtime: string | undefined, build: string | undefined): string =>
  runtime ?? build ?? ''

/**
 * A deployed console reads its settings from `/config.js`, which the vpole-console image writes at
 * start-up, so one build serves any domain. A value the file leaves out falls back to the
 * build-time `VITE_*` variable that Aspire and the ui-test build supply.
 */
export const consoleConfig = (): ConsoleConfig => {
  const runtime = window.__VPOLE_CONFIG__ ?? {}
  const build = import.meta.env
  return {
    apiBaseUrl: pick(runtime.apiBaseUrl, build.VITE_API_BASE_URL as string | undefined),
    keycloakUrl: pick(runtime.keycloakUrl, build.VITE_KEYCLOAK_URL as string | undefined),
    keycloakRealm: pick(runtime.keycloakRealm, build.VITE_KEYCLOAK_REALM as string | undefined),
    keycloakClientId: pick(
      runtime.keycloakClientId,
      build.VITE_KEYCLOAK_CLIENT_ID as string | undefined,
    ),
    realtimeEnabled:
      pick(runtime.realtimeEnabled, build.VITE_REALTIME_ENABLED as string | undefined) !== 'false',
  }
}
