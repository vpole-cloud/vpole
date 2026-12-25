// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PostgresCluster } from '../../types'
import { CopyFact } from '../../ui/CopyButton'
import { CredentialFacts, CredentialsButton, CredentialsNote } from './CredentialValues'
import { useRevealedCredentials } from './useRevealedCredentials'

/** What an application needs to use the database. */
export function PostgresConnect({
  cluster,
  canReveal,
}: {
  cluster: PostgresCluster
  canReveal: boolean
}) {
  const credentials = useRevealedCredentials(cluster)
  const endpoint = cluster.placement.endpoints.find(({ kind }) => kind === 'PostgreSql')
  return (
    <section className="panel" aria-label="Connect">
      <div className="panel__header">
        <h2 className="panel__title">Connect</h2>
        {canReveal && <CredentialsButton credentials={credentials} />}
      </div>
      {endpoint ? (
        <dl className="web-service-facts copy-facts">
          <CopyFact name="Host" value={endpoint.host} />
          <CopyFact name="Port" value={String(endpoint.port)} />
          {canReveal && <CredentialFacts credentials={credentials} />}
        </dl>
      ) : (
        <p>The address appears when the database is deployed.</p>
      )}
      <p className="field__hint">
        The address works only inside the cluster: for resources connected to this database and
        through Private Access. Connect a web service to it in the Dependencies section of that
        service.
      </p>
      {canReveal ? (
        <CredentialsNote credentials={credentials} cluster={cluster} />
      ) : (
        cluster.lifecycle === 'Active' && (
          <p className="field__hint">
            Your access does not include the user and the password of this database.
          </p>
        )
      )}
    </section>
  )
}
