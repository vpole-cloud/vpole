// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PostgresCluster } from '../../types'
import { Button, Notice } from '../../ui/components'
import { CopyFact } from '../../ui/CopyButton'
import type { RevealedCredentials } from './useRevealedCredentials'

/** Shows and hides the credentials. It stays one button, so the focus stays on it. */
export function CredentialsButton({
  credentials: { values, busy, available, show, hide },
  disabled = false,
}: {
  credentials: RevealedCredentials
  disabled?: boolean
}) {
  return (
    <Button
      variant={values ? 'default' : 'primary'}
      disabled={!values && (!available || busy || disabled)}
      onClick={values ? hide : show}
    >
      {busy ? 'Loading…' : values ? 'Hide credentials' : 'Show credentials'}
    </Button>
  )
}

/** The shown values as items of a list of facts. */
export function CredentialFacts({ credentials: { values } }: { credentials: RevealedCredentials }) {
  return (
    values && (
      <>
        <CopyFact name="User" value={values.username} />
        <CopyFact name="Password" value={values.password} />
        <CopyFact name="Connection string" value={values.connectionString} wide />
      </>
    )
  )
}

/** Why the credentials cannot be shown now, or what happens to shown ones. */
export function CredentialsNote({
  credentials: { values, available, error },
  cluster,
}: {
  credentials: RevealedCredentials
  cluster: PostgresCluster
}) {
  return (
    <>
      {error && <Notice tone="error">{error}</Notice>}
      {values ? (
        <p className="field__hint">
          The credentials disappear when you leave this page or the browser window. The activity
          records that you saw them.
        </p>
      ) : (
        !available && (
          <p className="field__hint">
            {cluster.placement.observedGeneration === 0
              ? 'The credentials can be shown after the first deployment.'
              : 'The credentials can be shown again when the current change is deployed.'}
          </p>
        )
      )}
    </>
  )
}
