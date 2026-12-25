// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState } from 'react'
import { ReactKeycloakProvider } from '@react-keycloak/web'
import keycloak from './keycloak'
import { CredentialVersionContext } from './credentialVersion'
import App from '../App'
import { safeIdentityRedirect } from '../modules/tenants/invitationHandoff'
// Takes the GitHub confirmation out of the address before Keycloak reads it.
import '../modules/platform/gitHubConfirmation'
import { SignedOutPage, SignInFailedPage } from './SignInPages'
import { signedOutPath } from './signInNavigation'

const invitation = window.location.pathname === '/invitations'
// Identity initialization is one document-lifetime configuration. Workspace navigation
// and credential renewal must never change it and restart the provider.
const identityInitOptions = {
  pkceMethod: 'S256' as const,
  // An invitation is readable before sign-in. Every other page needs a session.
  ...(invitation
    ? { onLoad: 'check-sso' as const, redirectUri: safeIdentityRedirect() }
    : { onLoad: 'login-required' as const }),
}

export function AuthenticatedApp() {
  return window.location.pathname === signedOutPath ? <SignedOutPage /> : <IdentitySession />
}

function IdentitySession() {
  const [version, setVersion] = useState(0)
  const [startFailed, setStartFailed] = useState(false)
  const onTokens = useCallback(() => setVersion((current) => current + 1), [])
  const onEvent = useCallback((event: string) => {
    if (event === 'onInitError') setStartFailed(true)
  }, [])
  return (
    <ReactKeycloakProvider
      authClient={keycloak}
      onTokens={onTokens}
      onEvent={onEvent}
      initOptions={identityInitOptions}
    >
      <CredentialVersionContext.Provider value={version}>
        {/* An invitation stays readable and says itself that sign-in is unavailable. */}
        {startFailed && !invitation ? (
          <SignInFailedPage />
        ) : (
          <App signInUnavailable={startFailed} />
        )}
      </CredentialVersionContext.Provider>
    </ReactKeycloakProvider>
  )
}
