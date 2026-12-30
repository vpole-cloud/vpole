// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceConnection } from './types'
import type { ConnectedResource } from './model'
import type { RemovableParts } from './removable'

/** Names the network connections when a question closes more than one. */
export const ClosingNetworks = ({ networks }: { networks: readonly ResourceConnection[] }) =>
  networks.length > 1 && (
    <>
      <p>All of these connections close:</p>
      <ul>
        {networks.map(({ id, name, endpointId, targets }) => (
          <li key={id}>
            {name}: {endpointId}
            {targets[0] && `, port ${targets[0].port}`}
          </li>
        ))}
      </ul>
    </>
  )

/** Says what this reader cannot remove. */
export function Remaining({
  connection,
  parts,
}: {
  connection: ConnectedResource
  parts: RemovableParts
}) {
  const stays = [
    ...(connection.networks.length > parts.networks.length ? ['the network access'] : []),
    ...(connection.secrets.length > parts.secrets.length ? ['the access to its secrets'] : []),
  ]
  return (
    stays.length > 0 && (
      <p>
        Something stays: {stays.join(' and ')}. It belongs to Git, or your access does not allow
        removing it.
      </p>
    )
  )
}
