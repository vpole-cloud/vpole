// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceDeletionConnections } from '../data/resourceDeletion'

/** What a deletion dialog says about the connections that go away with the resource. */
export function DeletionConnections({ connections }: { connections: ResourceDeletionConnections }) {
  const { visible, hiddenCount } = connections
  if (visible.length + hiddenCount === 0) return <p>No connections use it.</p>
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
