// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useLayoutEffect, useState, useSyncExternalStore } from 'react'
import { useKeycloak } from '@react-keycloak/web'
import { ApiError } from '../../api/transport'
import { consoleConfig } from '../../config/consoleConfig'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { restartSignIn } from '../../auth/signInNavigation'
import { Button, Notice } from '../../ui/components'
import { EntryPage } from '../../ui/EntryPage'
import { acceptTenantInvitation, invitationAction, previewTenantInvitation } from './api'
import type { InvitationPreview } from './types'
import { storeTabTenant } from '../../shell/tabTenant'
import {
  clearInvitationHandoff,
  captureInvitationFragment,
  getInvitationCapability,
  invitationHandoffHolds,
  subscribeInvitationCapability,
  type InvitationCapability,
  saveInvitationHandoff,
} from './invitationHandoff'

export function InvitationPage({ signInUnavailable = false }: { signInUnavailable?: boolean }) {
  const capability = useSyncExternalStore(subscribeInvitationCapability, getInvitationCapability)
  useLayoutEffect(captureInvitationFragment, [])
  return (
    <InvitationContent
      key={capability.epoch}
      capability={capability}
      signInUnavailable={signInUnavailable}
    />
  )
}

function InvitationContent({
  capability,
  signInUnavailable,
}: {
  capability: InvitationCapability
  signInUnavailable: boolean
}) {
  const { keycloak, initialized } = useKeycloak()
  const secret = capability.secret
  const [preview, setPreview] = useState<InvitationPreview | null>(null)
  const [unavailable, setUnavailable] = useState(false)
  const [message, setMessage] = useState('')
  const [previewFailed, setPreviewFailed] = useState(false)
  const [notKept, setNotKept] = useState(false)
  const [previewAttempt, setPreviewAttempt] = useState(0)
  const baseUrl = consoleConfig().apiBaseUrl
  const mutation = useScopedMutation(
    `invitation:${capability.epoch}:${keycloak.subject ?? 'guest'}`,
  )
  useEffect(() => {
    if (!secret || capability.signal.aborted) return
    const controller = new AbortController()
    const signal = AbortSignal.any([controller.signal, capability.signal])
    void previewTenantInvitation(baseUrl, secret, signal)
      .then((value) => {
        if (!signal.aborted) setPreview(value)
      })
      .catch((error: unknown) => {
        if (signal.aborted) return
        if (error instanceof ApiError && error.status === 410) setUnavailable(true)
        else setPreviewFailed(true)
      })
    return () => controller.abort()
  }, [baseUrl, secret, previewAttempt, capability.signal])
  useEffect(() => {
    if (initialized) clearInvitationHandoff()
  }, [initialized])
  const setup = () => {
    if (capability.signal.aborted) return
    void mutation
      .run(
        (signal) =>
          invitationAction<{ setupEmailSent: boolean }>(
            baseUrl,
            'onboarding',
            secret,
            undefined,
            AbortSignal.any([signal, capability.signal]),
          ),
        (result) => {
          if (capability.signal.aborted) return
          setMessage(
            result.setupEmailSent
              ? 'Check your email to finish account setup or verify your email. Then open your vPole invitation email to continue.'
              : 'Your account is ready. Sign in to accept this invitation.',
          )
        },
      )
      .catch(() => {})
  }
  const signIn = () => {
    if (capability.signal.aborted) return
    saveInvitationHandoff(secret)
    void keycloak.login({ redirectUri: `${window.location.origin}/invitations` })
  }
  const accept = () => {
    if (capability.signal.aborted) return
    void mutation
      .run(
        (signal) =>
          acceptTenantInvitation(
            baseUrl,
            secret,
            keycloak.token,
            AbortSignal.any([signal, capability.signal]),
          ),
        (result) => {
          if (capability.signal.aborted) return
          storeTabTenant(keycloak.subject ?? '', result.tenantId)
          window.location.replace('/')
        },
      )
      .catch(() => {})
  }
  const switchAccount = () => {
    if (capability.signal.aborted) return
    saveInvitationHandoff(secret)
    void keycloak.logout({ redirectUri: `${window.location.origin}/invitations` })
  }
  const retrySignIn = () => {
    if (capability.signal.aborted) return
    // A reload starts the identity client again, but only the handoff brings the secret to it.
    saveInvitationHandoff(secret)
    if (invitationHandoffHolds(secret)) restartSignIn()
    else setNotKept(true)
  }
  if (!secret)
    return (
      <EntryPage title="Join a tenant" sun="low">
        <p>Open the link in your vPole invitation email to continue.</p>
        <OpenConsole />
      </EntryPage>
    )
  if (unavailable)
    return (
      <EntryPage title="Invitation unavailable" sun="low" error>
        <p>
          This invitation has expired, was revoked, or has already been used. Ask the tenant
          administrator for a new invitation.
        </p>
        <OpenConsole />
      </EntryPage>
    )
  if (previewFailed)
    return (
      <EntryPage title="Unable to load the invitation" sun="low" error>
        <p>This can be temporary. If it continues, tell the person who invited you.</p>
        <Button
          variant="primary"
          onClick={() => {
            setPreviewFailed(false)
            setPreviewAttempt((attempt) => attempt + 1)
          }}
        >
          Try again
        </Button>
      </EntryPage>
    )
  if (!preview)
    return (
      <EntryPage title="Loading invitation…" sun="up" delayed>
        <p role="status">Reading what you are invited to.</p>
      </EntryPage>
    )

  const email = keycloak.tokenParsed?.email as string | undefined
  const verified = keycloak.tokenParsed?.email_verified === true
  const sameEmail = email?.trim().toLowerCase() === preview.email.toLowerCase()
  const signInDown = signInUnavailable && !keycloak.authenticated
  const roles = [
    ...(preview.role ? [{ role: preview.role, place: 'in the whole tenant' }] : []),
    ...preview.resourceGroupRoles.map(({ resourceGroupName, role }) => ({
      role,
      place: `in the group ${resourceGroupName}`,
    })),
  ]
  return (
    <EntryPage title={`Join ${preview.tenantName}`} sun={signInDown ? 'none' : 'up'}>
      <p>{roles.length === 1 ? 'You will get this role:' : 'You will get these roles:'}</p>
      <ul className="entry__roles" aria-label="Roles">
        {roles.map(({ role, place }) => (
          <li key={place}>
            <strong>{role}</strong> <span>{place}</span>
          </li>
        ))}
      </ul>
      {message && <Notice>{message}</Notice>}
      {Boolean(mutation.error) && (
        <Notice tone="error">
          {mutation.error instanceof Error
            ? mutation.error.message
            : 'Unable to complete this action.'}
        </Notice>
      )}
      {signInDown ? (
        <>
          <Notice tone="error">
            Sign-in is unavailable. The identity provider did not answer, so you cannot accept the
            invitation now.
          </Notice>
          {notKept ? (
            <Notice>
              Your browser does not keep the invitation for another try. Open the link in your
              invitation email again.
            </Notice>
          ) : (
            <Button variant="primary" onClick={retrySignIn}>
              Try again
            </Button>
          )}
          <p>This invitation is for {preview.email}.</p>
        </>
      ) : !keycloak.authenticated ? (
        <>
          <p>This invitation is for {preview.email}. Sign in with this email to accept it.</p>
          <Button variant="primary" disabled={mutation.busy || !initialized} onClick={signIn}>
            Sign in
          </Button>
          <p>No account yet, or the email is not verified? vPole sends you an email for that.</p>
          <Button disabled={mutation.busy || !initialized} onClick={setup}>
            Set up account or verify email
          </Button>
        </>
      ) : sameEmail && verified ? (
        <>
          <Button variant="primary" disabled={mutation.busy} onClick={accept}>
            Accept invitation
          </Button>
          <p>
            Signed in as {email}.{' '}
            <Button variant="link" disabled={mutation.busy} onClick={switchAccount}>
              Use another account
            </Button>
          </p>
        </>
      ) : sameEmail ? (
        <>
          <Notice tone="error">
            This invitation is for {preview.email}. You are signed in as {email}, but this email is
            not verified yet.
          </Notice>
          <Button variant="primary" disabled={mutation.busy || !initialized} onClick={setup}>
            Set up account or verify email
          </Button>
          <p>
            <Button variant="link" disabled={mutation.busy} onClick={switchAccount}>
              Use another account
            </Button>
          </p>
        </>
      ) : (
        <>
          <Notice tone="error">
            This invitation is for {preview.email}. You are signed in as{' '}
            {email ?? 'an account without an email'}.
          </Notice>
          <Button variant="primary" disabled={mutation.busy} onClick={switchAccount}>
            Use another account
          </Button>
        </>
      )}
      <p>
        The invitation expires on{' '}
        {new Date(preview.expiresAtUtc).toLocaleString(undefined, {
          dateStyle: 'long',
          timeStyle: 'short',
        })}
        .
      </p>
    </EntryPage>
  )
}

/** A member may open a used invitation again, and the console is where they want to be. */
const OpenConsole = () => (
  <p>
    Already a member? <a href="/">Open the console</a>
  </p>
)
