// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog, Notice } from '../../ui/components'
import { LostToARestore, Names } from '../connections/ConnectionsSection'
import { ClosingNetworks, Remaining } from '../connections/DisconnectParts'
import { secretType, type BoundVariable, type ConnectedResource } from '../connections/model'
import type { RemovableParts } from '../connections/removable'
import { brokenConsequence } from './connections'
import type { WebService } from './types'
import { connectionRefusal, useConnectionWrites } from './useConnectionWrites'

/**
 * Removes the access of a service. It is also a safety action, so a reader who may not change the service, or whose
 * service belongs to Git, can do it too: the variables stay then, and the question says what this leads to.
 */
export function DisconnectQuestion({
  service,
  connection,
  parts,
  broken,
  suspended,
  canConfigure,
  seesAll,
  onChanged,
  onClose,
}: {
  service: WebService
  connection: ConnectedResource
  parts: RemovableParts
  broken: readonly BoundVariable[]
  /** Those of `broken` that a restore would make work again. */
  suspended: readonly BoundVariable[]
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
      <ClosingNetworks networks={parts.networks} />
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
          <p>
            It also removes these, which name something that is suspended or not there any more:
          </p>
          <Names variables={others} />
          <LostToARestore suspended={suspended.filter((variable) => others.includes(variable))} />
        </>
      )}
      <Remaining connection={connection} parts={parts} />
    </ConfirmationDialog>
  )
}
