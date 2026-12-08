// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type Keycloak from 'keycloak-js'

/**
 * Replaces `auth/keycloak.ts` in the ui-test build only (see `vite.config.ts`). The production build
 * check rejects any bundle that contains this marker.
 */
export const uiTestAuthMarker = 'pole-ui-test-auth'

export interface UiTestIdentity {
  subject: string
  username: string
  roles?: string[]
}

export interface UiTestState {
  identity?: UiTestIdentity
  authCalls?: string[]
  /** Connects the fake realtime hub in `uiTestRealtime.ts`. */
  realtime?: boolean
}

declare global {
  interface Window {
    __POLE_UI_TEST__?: UiTestState
  }
}

const base64Url = (value: unknown) =>
  btoa(JSON.stringify(value)).replaceAll('+', '-').replaceAll('/', '_').replaceAll('=', '')

const unsignedToken = (claims: Record<string, unknown>) =>
  `${base64Url({ alg: 'none', typ: 'JWT' })}.${base64Url(claims)}.${uiTestAuthMarker}`

const record = (call: string) => {
  const state = (window.__POLE_UI_TEST__ ??= {})
  ;(state.authCalls ??= []).push(call)
}

/** Answers like keycloak-js after `check-sso`: signed in when the test supplied an identity. */
class UiTestKeycloak {
  authenticated = false
  subject?: string
  token?: string
  idToken?: string
  refreshToken?: string
  tokenParsed?: Record<string, unknown>
  onReady?: (authenticated?: boolean) => void
  onAuthSuccess?: () => void
  onAuthLogout?: () => void

  init(): Promise<boolean> {
    const identity = window.__POLE_UI_TEST__?.identity
    if (identity) {
      const claims = {
        sub: identity.subject,
        preferred_username: identity.username,
        realm_access: { roles: identity.roles ?? [] },
        exp: Math.floor(Date.now() / 1000) + 3600,
      }
      this.authenticated = true
      this.subject = identity.subject
      this.tokenParsed = claims
      this.token = unsignedToken(claims)
      this.idToken = unsignedToken({ sub: identity.subject })
      this.refreshToken = unsignedToken({ sub: identity.subject, typ: 'Refresh' })
    }
    this.onReady?.(this.authenticated)
    if (this.authenticated) this.onAuthSuccess?.()
    return Promise.resolve(this.authenticated)
  }

  updateToken(): Promise<boolean> {
    return Promise.resolve(false)
  }

  login(): Promise<void> {
    record('login')
    return Promise.resolve()
  }

  logout(): Promise<void> {
    record('logout')
    this.authenticated = false
    this.subject = this.token = this.idToken = this.refreshToken = this.tokenParsed = undefined
    this.onAuthLogout?.()
    return Promise.resolve()
  }
}

const keycloak = new UiTestKeycloak() as unknown as Keycloak

export default keycloak
