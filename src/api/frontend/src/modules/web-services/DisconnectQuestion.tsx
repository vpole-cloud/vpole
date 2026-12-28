// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog, Notice } from '../../ui/components'
import type { ConsumerSecretBinding } from '../secrets/types'
import {
  brokenConsequence,
  secretType,
  type BoundVariable,
  type ServiceConnection,
} from './connections'
import type { ResourceConnection } from './connectionTypes'
import type { WebService } from './types'
import { connectionRefusal, useConnectionWrites } from './useConnectionWrites'
import { Names } from './WebServiceConnections'

/**
 * Removes the access of a service. It is also a safety action, so a reader who may not change the service, or whose
 * service belongs to Git, can do it too: the variables stay then, and the question says what this leads to.
 */
export function DisconnectQuestion({
  service,
  connection,
  parts,
  broken,
  canConfigure,
  seesAll,
  onChanged,
  onClose,
}: {
  service: WebService
  connection: ServiceConnection
  /** What this reader can remove; the rest belongs to Git or needs another permission. */
  parts: { networks: ResourceConnection[]; secrets: ConsumerSecretBinding[] }
  broken: readonly BoundVariable[]
  /** Whether the variables can be removed too. */
  canConfigure: boolean
  seesAll: boolean
  onChanged: () => Promise<unknown>
  onClose: () => void
}) {
  const { notifications } = useAppServices()
  const allowed = parts.networks.length + parts.secrets.length > 0
  const writes = useConnectionWrites(service, { allowed, seesAll }, onChanged)
  const called = connection.name ?? connection.id
  const removed = new Set([
    ...parts.networks.map(({ id }) => id),
    ...parts.secrets.map(({ secret }) => secret.id),
  ])
  const affected = connection.variables.filter(({ referenceId }) => removed.has(referenceId))
  // The server refuses to save the service while such a variable stays.
  const others = affected.length
    ? broken.filter(({ name }) => !affected.some((variable) => variable.name === name))
    : []
  const stays = [
    ...(connection.networks.length > parts.networks.length ? ['the network access'] : []),
    ...(connection.secrets.length > parts.secrets.length ? ['the access to its secrets'] : []),
  ]
  return (
    <ConfirmationDialog
      title={`Disconnect ${called}?`}
      confirmLabel="Disconnect"
      busy={writes.busy}
      failure={
        writes.error
          ? `${connectionRefusal(writes.error)}${
              writes.done.includes('variables')
                ? ' The variables are removed already. Disconnect again to remove the rest.'
                : ''
            }`
          : null
      }
      onCancel={() => {
        writes.clearError()
        onClose()
      }}
      onConfirm={() =>
        void writes.disconnect(
          {
            networkIds: parts.networks.map(({ id }) => id),
            secretIds: parts.secrets.map(({ secret }) => secret.id),
            // What the question names, and nothing else.
            variables: [...affected, ...others].map(({ name }) => name),
          },
          !canConfigure,
          () => {
            onClose()
            notifications.publish(`${called} is disconnected from ${service.name}.`)
          },
        )
      }
    >
      <p>
        {connection.type === secretType
          ? `${service.name} may not read ${called} any more.`
          : `${service.name} cannot reach ${called} any more.`}{' '}
        {affected.length > 0 && canConfigure
          ? 'Running instances lose the access at once, before the new ones run.'
          : 'Running instances lose the access at once.'}{' '}
        {called} itself stays.
      </p>
      {parts.networks.length > 1 && (
        <>
          <p>All of these connections close:</p>
          <ul>
            {parts.networks.map(({ id, name, endpointId, targets }) => (
              <li key={id}>
                {name}: {endpointId}
                {targets[0] && `, port ${targets[0].port}`}
              </li>
            ))}
          </ul>
        </>
      )}
      {affected.length > 0 &&
        (canConfigure ? (
          <>
            <p>A new release removes these variables:</p>
            <Names variables={affected} />
          </>
        ) : (
          <Notice tone="warning">
            <p>
              These variables stay, because{' '}
              {service.gitOps
                ? 'Git manages the service'
                : 'your access does not allow changing the service'}
              . {brokenConsequence(service, affected.length)}
            </p>
            <Names variables={affected} />
          </Notice>
        ))}
      {others.length > 0 && canConfigure && (
        <>
          <p>It also removes these, which name something that is not there any more:</p>
          <Names variables={others} />
        </>
      )}
      {stays.length > 0 && (
        <p>
          Something stays: {stays.join(' and ')}. It belongs to Git, or your access does not allow
          removing it.
        </p>
      )}
    </ConfirmationDialog>
  )
}
