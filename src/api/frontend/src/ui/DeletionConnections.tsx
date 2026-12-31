// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  LostConnections,
  ResourceDeletionConnection,
  ResourceDeletionConnections,
} from '../data/resourceDeletion'
import type { useScopedQuery } from '../data/useScopedQuery'
import { Button, Notice } from './components'

/** The connections in a deletion dialog, or why they are not there yet. */
export function DeletionConnectionsState({
  connections,
  restorable = false,
}: {
  connections: Pick<
    ReturnType<typeof useScopedQuery<ResourceDeletionConnections>>,
    'status' | 'resource' | 'error' | 'refresh'
  >
  /** Whether a restore brings the resource back with its connections. */
  restorable?: boolean
}) {
  if (connections.status === 'success' && connections.resource)
    return <DeletionConnections connections={connections.resource} restorable={restorable} />
  return connections.status === 'error' ? (
    <Notice tone="error">
      <p>Unable to load its connections. {connections.error}</p>
      <Button onClick={() => void connections.refresh()}>Retry connections</Button>
    </Notice>
  ) : (
    <p>Loading its connections…</p>
  )
}

const hiddenText = (count: number) =>
  `${count} ${count === 1 ? 'connection' : 'connections'} in groups you cannot see`

function ConnectionList({ connections }: { connections: readonly ResourceDeletionConnection[] }) {
  return (
    <ul className="deletion-connections">
      {connections.map(({ id, name, source, destination }) => (
        <li key={id}>
          <strong>{name}</strong> · {source.name ?? source.resourceId} →{' '}
          {destination.name ?? destination.resourceId}
        </li>
      ))}
    </ul>
  )
}

/** What a deletion dialog says about the connections that close with the resource. */
function DeletionConnections({
  connections: { visible, hiddenCount },
  restorable,
}: {
  connections: ResourceDeletionConnections
  restorable: boolean
}) {
  if (visible.length + hiddenCount === 0) return <p>It has no connections.</p>
  const verb = restorable ? 'closes' : 'removes'
  return (
    <>
      {visible.length > 0 ? (
        <>
          <p>This also {verb} these connections:</p>
          <ConnectionList connections={visible} />
          {hiddenCount > 0 && <p>and {hiddenText(hiddenCount)}.</p>}
        </>
      ) : (
        <p>
          This also {verb} {hiddenText(hiddenCount)}.
        </p>
      )}
      {restorable && (
        <p>A restore opens {visible.length + hiddenCount === 1 ? 'it' : 'them'} again.</p>
      )}
    </>
  )
}

/** After a restore: the connections that did not come back. */
export function LostConnectionsNotice({
  lost: { visible, hiddenCount },
  onHide,
}: {
  lost: LostConnections
  onHide: () => void
}) {
  return (
    <Notice tone="warning">
      <p>
        {visible.length > 0
          ? 'It is restored without these connections, because the endpoint that they used does not exist any more:'
          : `It is restored without ${hiddenText(hiddenCount)}, because the endpoint that ${hiddenCount === 1 ? 'it' : 'they'} used does not exist any more.`}
      </p>
      {visible.length > 0 && <ConnectionList connections={visible} />}
      {visible.length > 0 && hiddenCount > 0 && <p>and {hiddenText(hiddenCount)}.</p>}
      <Button onClick={onHide}>Hide</Button>
    </Notice>
  )
}
