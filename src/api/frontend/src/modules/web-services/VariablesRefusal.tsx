// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { useAppServices } from '../../shell/AppContext'
import { useConnectionReads } from '../connections/useConnectionReads'
import { serviceConnections, sourceOf } from './connections'
import type { WebService } from './types'
import { connectionRefusal } from './useConnectionWrites'

/** A refusal because of a variable, on a page that shows no connections: it names the variables and leads to them. */
export function VariablesRefusal({ service, error }: { service: WebService; error: unknown }) {
  const { navigation } = useAppServices()
  const { known } = useConnectionReads(sourceOf(service), true, (reads) =>
    serviceConnections(service, reads),
  )
  const { broken = [], unknown = [] } = known ?? {}
  // A connection that the reader may not see can be fine, so it is named only when the server misses a connection.
  const missing = error instanceof ApiError && error.problem?.reasonCode === 'ConnectionUnavailable'
  const variables = broken.length ? broken : missing ? unknown : []
  return (
    <>
      {variables.length > 0
        ? `Refused: ${variables.map(({ name }) => name).join(', ')} ${variables.length === 1 ? 'names' : 'name'} a connection or a secret that is suspended or not there any more${broken.length ? '' : ', or that you may not see'}.`
        : connectionRefusal(error)}{' '}
      <a href={navigation.href('web-services', service.id, 'connections')}>Open Connections</a>
    </>
  )
}
