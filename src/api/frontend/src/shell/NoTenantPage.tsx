// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import type { NoTenants } from '../hooks/useTenants'
import { Button, Notice } from '../ui/components'
import { EntryPage } from '../ui/EntryPage'

/** Replaces the console for a person without a tenant. Finding one brings the console back. */
export function NoTenantPage({
  email,
  none,
  administrationHref,
  guideHref,
  onSignOut,
}: {
  email?: string
  none: NoTenants
  /** The administration area, for a platform administrator. */
  administrationHref?: string
  guideHref?: string
  onSignOut: () => void
}) {
  const [state, setState] = useState<'idle' | 'checking' | 'none' | 'failed'>('idle')
  const checkAgain = async () => {
    // The button stays enabled, because a disabled one loses the focus.
    if (state === 'checking') return
    setState('checking')
    setState((await none.check()) ? 'none' : 'failed')
  }
  // A later read in the background can succeed, and then only its answer counts.
  const failed = state === 'failed' && none.failure
  return (
    <EntryPage title="You have no tenant yet" sun="low">
      <p>
        A tenant is a workspace with its own services and members. Ask an owner to invite{' '}
        {email ?? 'you'}.
      </p>
      <Button variant="primary" onClick={() => void checkAgain()}>
        Check again
      </Button>
      <p role="status" className="entry__result">
        {state === 'checking' && 'Checking…'}
        {(state === 'none' || (state === 'failed' && !none.failure)) &&
          'Still no tenant. If you have an invitation, open the link in its email to join.'}
      </p>
      {failed && <Notice tone="error">{failed}</Notice>}
      {administrationHref && (
        <p>
          You are a platform administrator. <a href={administrationHref}>Open Administration</a>
        </p>
      )}
      {guideHref && (
        <p>
          <a href={guideHref}>Read how vPole works</a>
        </p>
      )}
      <p>
        <Button variant="link" onClick={onSignOut}>
          Sign out
        </Button>
      </p>
    </EntryPage>
  )
}
