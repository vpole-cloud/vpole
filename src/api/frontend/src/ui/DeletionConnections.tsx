// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceDeletionConnections } from '../data/resourceDeletion'
import type { useScopedQuery } from '../data/useScopedQuery'
import { Button, Notice } from './components'

/** The connections in a deletion dialog, or why they are not there yet. */
export function DeletionConnectionsState({
  connections,
}: {
  connections: Pick<
    ReturnType<typeof useScopedQuery<ResourceDeletionConnections>>,
    'status' | 'resource' | 'error' | 'refresh'
  >
}) {
  if (connections.status === 'success' && connections.resource)
    return <DeletionConnections connections={connections.resource} />
  return connections.status === 'error' ? (
    <Notice tone="error">
      <p>Unable to load its connections. {connections.error}</p>
      <Button onClick={() => void connections.refresh()}>Retry connections</Button>
    </Notice>
  ) : (
    <p>Loading its connections…</p>
  )
}

/** What a deletion dialog says about the connections that go away with the resource. */
function DeletionConnections({ connections }: { connections: ResourceDeletionConnections }) {
  const { visible, hiddenCount } = connections
  if (visible.length + hiddenCount === 0) return <p>It has no connections.</p>
  const hidden = `${hiddenCount} ${hiddenCount === 1 ? 'connection' : 'connections'} in groups you cannot see`
  if (visible.length === 0) return <p>This also removes {hidden}.</p>
  return (
    <>
      <p>This also removes these connections:</p>
      <ul className="deletion-connections">
        {visible.map(({ id, name, source, destination }) => (
          <li key={id}>
            <strong>{name}</strong> · {source.name ?? source.resourceId} →{' '}
            {destination.name ?? destination.resourceId}
          </li>
        ))}
      </ul>
      {hiddenCount > 0 && <p>and {hidden}.</p>}
    </>
  )
}
