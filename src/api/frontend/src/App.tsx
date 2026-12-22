// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import './App.css'
import { useContext, useState } from 'react'
import { CredentialVersionContext } from './auth/credentialVersion'
import { SessionQueries } from './data/SessionQueries'
import { sessionIdentity } from './data/querySession'
import { useKeycloak } from '@react-keycloak/web'
import { InvitationPage } from './modules/tenants/InvitationPage'
import { AppShell } from './shell/AppShell'
import { useTenants } from './hooks/useTenants'
import { readIntegrationNavigation } from './modules/platform/integrationsState'
import { appRegistry } from './modules'
import { RealtimeProvider } from './realtime/RealtimeProvider'
import { consoleConfig } from './config/consoleConfig'
import { realtimeEnabled } from './realtime/enabled'
import { useRealtime } from './realtime/context'
import { RedirectingPage, SessionEndedPage, StartingPage } from './auth/SignInPages'
import { signedOutPath } from './auth/signInNavigation'

type RoleClaims = {
  roles?: string[]
  realm_access?: { roles?: string[] }
  resource_access?: Record<string, { roles?: string[] }>
}
const hasPlatformAdminClaim = (claims?: RoleClaims) =>
  [
    ...(claims?.roles ?? []),
    ...(claims?.realm_access?.roles ?? []),
    ...Object.values(claims?.resource_access ?? {}).flatMap((resource) => resource.roles ?? []),
  ].includes('pole-platform-admin')

const initialViewId = readIntegrationNavigation(
  window.location.search,
  appRegistry.views.map((view) => view.id),
).view

function App() {
  useContext(CredentialVersionContext)
  const { keycloak, initialized } = useKeycloak()
  const authenticated = Boolean(keycloak.authenticated)
  // Kept here because a session change replaces everything below SessionQueries.
  const [hadSession, setHadSession] = useState(authenticated)
  if (authenticated && !hadSession) setHadSession(true)
  const identity = sessionIdentity(
    consoleConfig().apiBaseUrl,
    authenticated ? (keycloak.subject ?? '') : undefined,
  )
  return (
    <SessionQueries identity={identity}>
      <RealtimeProvider
        baseUrl={consoleConfig().apiBaseUrl}
        token={authenticated ? keycloak.token : undefined}
        userId={keycloak.subject}
        platformAdminClaim={hasPlatformAdminClaim(keycloak.tokenParsed as RoleClaims | undefined)}
        enabled={authenticated && realtimeEnabled()}
      >
        {window.location.pathname === '/invitations' ? (
          <InvitationPage />
        ) : authenticated ? (
          <AuthenticatedWorkspace />
        ) : hadSession ? (
          <SessionEndedPage />
        ) : initialized ? (
          <RedirectingPage />
        ) : (
          <StartingPage />
        )}
      </RealtimeProvider>
    </SessionQueries>
  )
}

function AuthenticatedWorkspace() {
  const realtime = useRealtime()
  const { keycloak } = useKeycloak()
  const apiBaseUrl = consoleConfig().apiBaseUrl
  const token = keycloak.token
  const tenants = useTenants(apiBaseUrl, token, true, keycloak.subject ?? '')
  const claims = keycloak.tokenParsed as RoleClaims | undefined
  return (
    <AppShell
      registry={appRegistry}
      initialViewId={initialViewId}
      tenants={tenants}
      api={{ baseUrl: apiBaseUrl, token }}
      auth={{
        userId: keycloak.subject ?? '',
        userName: keycloak.tokenParsed?.preferred_username,
        isPlatformAdmin:
          hasPlatformAdminClaim(claims) && (realtime?.platformAllowed(apiBaseUrl) ?? true),
        logout: () => {
          void (async () => {
            await realtime?.logout()
            await keycloak.logout({ redirectUri: `${window.location.origin}${signedOutPath}` })
          })()
        },
      }}
    />
  )
}

export default App
