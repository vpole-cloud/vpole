// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { ApiError, validationMessage } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { recoverTenantOwner } from './api'
import type { TenantOwnerRecovery } from './types'

const deniedMessage = 'Owner recovery is available to platform administrators.'
const maximumReasonLength = 500

/**
 * Restores an Owner to a tenant with none reachable. The administrator gains no tenant access: a member with the
 * email becomes an Owner, anyone else receives an Owner invitation that replaces one still pending.
 */
export function OwnerRecoveryView() {
  const { api, auth } = useAppServices()
  const scope = useApiScope(api)
  if (!auth.isPlatformAdmin)
    return (
      <section className="panel">
        <h1>Owner recovery</h1>
        <EmptyState title="Owner recovery unavailable">{deniedMessage}</EmptyState>
      </section>
    )
  // A draft and its result belong to one administrator session.
  return <OwnerRecovery key={scope.identity} />
}

function OwnerRecovery() {
  const { api, navigation } = useAppServices()
  const scope = useApiScope(api)
  const mutation = useScopedMutation(scope.identity)
  const [tenantId, setTenantId] = useState('')
  const [email, setEmail] = useState('')
  const [reason, setReason] = useState('')
  const [result, setResult] = useState<TenantOwnerRecovery | null>(null)
  const registerUnsavedChanges = navigation.registerUnsavedChanges
  const dirty = Boolean(tenantId.trim() || email.trim() || reason.trim())
  useEffect(
    () => (dirty ? registerUnsavedChanges('owner recovery') : undefined),
    [dirty, registerUnsavedChanges],
  )
  const ready = Boolean(tenantId.trim() && email.trim() && reason.trim())
  const submit = () => {
    if (!ready) return
    const command = { tenantId: tenantId.trim(), email: email.trim(), reason: reason.trim() }
    setResult(null)
    void mutation
      .run(
        (signal) =>
          recoverTenantOwner(
            api.baseUrl,
            command.tenantId,
            command.email,
            command.reason,
            scope.credential(),
            signal,
          ),
        (recovery) => {
          if (!scope.isCurrent()) return
          setTenantId('')
          setEmail('')
          setReason('')
          setResult(recovery)
        },
      )
      .catch(() => {})
  }
  const error = mutation.error
  return (
    <section className="panel" aria-label="Owner recovery">
      <h1>Owner recovery</h1>
      <p className="field__hint">
        Restore an Owner to a tenant that has none reachable. A current member with this email
        address becomes an Owner; anyone else receives an Owner invitation and becomes an Owner only
        after accepting it; an invitation still pending for the address is replaced and its earlier
        link stops working. Nobody is demoted or removed, and you do not join the tenant. Recovery
        is for someone else: your own email address is rejected, and an Owner invites you like
        anyone else. A change is recorded with its reason in the platform and tenant activity; a
        request for someone who already is an Owner only in the platform activity.
      </p>
      {result && <Notice tone="success">{resultMessage(result)}</Notice>}
      {Boolean(error) && <Notice tone="error">{errorMessage(error)}</Notice>}
      <form
        onSubmit={(event) => {
          event.preventDefault()
          submit()
        }}
      >
        <RequiredFieldsNote />
        <Field label="Tenant ID">
          <input
            required
            value={tenantId}
            onChange={(event) => setTenantId(event.target.value)}
            disabled={mutation.busy}
          />
        </Field>
        <Field label="Email address">
          <input
            type="email"
            required
            maxLength={254}
            value={email}
            onChange={(event) => setEmail(event.target.value)}
            disabled={mutation.busy}
          />
        </Field>
        <Field label="Reason" hint="Recorded in the audit logs, for example a support ticket.">
          <input
            required
            maxLength={maximumReasonLength}
            value={reason}
            onChange={(event) => setReason(event.target.value)}
            disabled={mutation.busy}
          />
        </Field>
        <Button type="submit" variant="primary" disabled={mutation.busy || !ready}>
          Recover owner
        </Button>
      </form>
    </section>
  )
}

function resultMessage(result: TenantOwnerRecovery) {
  switch (result.result) {
    case 'Promoted':
      return `${result.email} is now an Owner of tenant ${result.tenantId}.`
    case 'AlreadyOwner':
      return `${result.email} is already an Owner of tenant ${result.tenantId}. Nothing changed.`
    case 'Invited':
      return `${
        result.replacedInvitation
          ? 'The pending invitation was replaced; its earlier link no longer works. '
          : ''
      }An Owner invitation for tenant ${result.tenantId} was sent to ${result.email}${
        result.invitationExpiresAtUtc
          ? `. It expires ${new Date(result.invitationExpiresAtUtc).toLocaleString()}`
          : ''
      }. The recipient becomes an Owner after accepting it.`
  }
}

function errorMessage(error: unknown) {
  if (!(error instanceof ApiError)) return 'The owner could not be recovered.'
  if (error.status === 404) return 'Tenant not found. Check the tenant ID.'
  // The only unprocessable request targets the caller (tenants.owner-recovery.self-target).
  if (error.status === 422)
    return 'You cannot recover yourself as Owner. Enter the email address of someone else; to get access yourself, ask an Owner to invite you.'
  // The pending invitation for the email changed while it was being replaced.
  if (error.status === 409)
    return 'The invitation for this email address changed meanwhile. Try again.'
  if (error.status === 403) return deniedMessage
  const fields = ['tenantId', 'email', 'reason']
    .map((field) => validationMessage(error, field))
    .filter(Boolean)
  return fields.length > 0 ? fields.join(' ') : error.message
}
