// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from '../../types'
import { CopyFact } from '../../ui/CopyButton'

/** What an application needs to use the service. */
export function RedisConnect({ placement }: { placement: ResourcePlacement }) {
  const endpoint = placement.endpoints.find(({ kind }) => kind === 'Redis')
  return (
    <section className="panel" aria-label="Connect">
      <h2 className="panel__title">Connect</h2>
      {endpoint ? (
        <dl className="web-service-facts copy-facts">
          <CopyFact name="Host" value={endpoint.host} />
          <CopyFact name="Port" value={String(endpoint.port)} />
        </dl>
      ) : (
        <p>The address appears when the service is deployed.</p>
      )}
      <p className="field__hint">
        The address works only inside the cluster: for resources connected to this service and
        through Private Access. Connect a web service to it in the Connections section of that
        service.
      </p>
      <p className="field__hint">
        This Redis asks for no user and no password. The host and the port are all that an
        application needs.
      </p>
    </section>
  )
}
