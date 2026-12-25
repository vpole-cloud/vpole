// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type Keycloak from 'keycloak-js'
import type { KeycloakInitOptions, KeycloakLoginOptions, KeycloakLogoutOptions } from 'keycloak-js'

/**
 * Replaces `auth/keycloak.ts` in the ui-test build only (see `vite.config.ts`). The production build
 * check rejects any bundle that contains this marker.
 */
export const uiTestAuthMarker = 'pole-ui-test-auth'

export const uiTestIdentityProviderUrl = 'http://keycloak.ui-test.invalid'

export interface UiTestIdentity {
  subject: string
  username: string
  email?: string
  /** True unless a test says otherwise, as for every account that finished its setup. */
  emailVerified?: boolean
  roles?: string[]
}

export interface UiTestState {
  identity?: UiTestIdentity
  /** Makes the client fail to start, as when the identity provider does not answer. */
  identityUnavailable?: boolean
  /** Connects the fake realtime hub in `uiTestRealtime.ts`. */
  realtime?: boolean
}

declare global {
  interface Window {
    __POLE_UI_TEST__?: UiTestState
    /** Ends the session while the console is open, as an expired refresh token does. */
    __POLE_UI_TEST_END_SESSION__?: () => void
  }
}

const base64Url = (value: unknown) =>
  btoa(JSON.stringify(value)).replaceAll('+', '-').replaceAll('/', '_').replaceAll('=', '')

const unsignedToken = (claims: Record<string, unknown>) =>
  `${base64Url({ alg: 'none', typ: 'JWT' })}.${base64Url(claims)}.${uiTestAuthMarker}`

/** Where the client sends the browser; a UI test serves these pages (see the `identityProvider` fixture). */
const openIdentityProvider = (page: 'login' | 'logout', redirectUri = window.location.href) => {
  const url = new URL(`${uiTestIdentityProviderUrl}/${page}`)
  url.searchParams.set('redirect_uri', redirectUri)
  window.location.assign(url)
}

/** Answers like keycloak-js: signed in when the test supplied an identity, else redirected if required. */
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

  init(options?: KeycloakInitOptions): Promise<boolean> {
    if (window.__POLE_UI_TEST__?.identityUnavailable)
      return Promise.reject(new Error('Timeout when waiting for 3rd party check iframe message.'))
    const identity = window.__POLE_UI_TEST__?.identity
    if (identity) {
      const claims = {
        sub: identity.subject,
        preferred_username: identity.username,
        email: identity.email,
        email_verified: identity.email !== undefined && (identity.emailVerified ?? true),
        realm_access: { roles: identity.roles ?? [] },
        exp: Math.floor(Date.now() / 1000) + 3600,
      }
      this.authenticated = true
      this.subject = identity.subject
      this.tokenParsed = claims
      this.token = unsignedToken(claims)
      this.idToken = unsignedToken({ sub: identity.subject })
      this.refreshToken = unsignedToken({ sub: identity.subject, typ: 'Refresh' })
      window.__POLE_UI_TEST_END_SESSION__ = () => {
        this.authenticated = false
        this.token = this.idToken = this.refreshToken = this.subject = this.tokenParsed = undefined
        this.onAuthLogout?.()
      }
    } else if (options?.onLoad === 'login-required') return this.login()
    this.onReady?.(this.authenticated)
    if (this.authenticated) this.onAuthSuccess?.()
    return Promise.resolve(this.authenticated)
  }

  updateToken(): Promise<boolean> {
    return Promise.resolve(false)
  }

  /** Never settles, like the real client: the browser is leaving the page. */
  login(options?: KeycloakLoginOptions): Promise<never> {
    openIdentityProvider('login', options?.redirectUri)
    return new Promise(() => {})
  }

  logout(options?: KeycloakLogoutOptions): Promise<void> {
    openIdentityProvider('logout', options?.redirectUri)
    return Promise.resolve()
  }
}

const keycloak = new UiTestKeycloak() as unknown as Keycloak

export default keycloak
