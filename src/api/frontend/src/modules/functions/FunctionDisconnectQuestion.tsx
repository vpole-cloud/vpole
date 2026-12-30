// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog, Notice } from '../../ui/components'
import { Names } from '../connections/ConnectionsSection'
import { ClosingNetworks, Remaining } from '../connections/DisconnectParts'
import {
  secretType,
  type BoundVariable,
  type ConnectedResource,
  type ConnectionSource,
} from '../connections/model'
import type { RemovableParts } from '../connections/removable'
import type { WaitingDisconnection } from './FunctionConnections'
import { connectionRefusal, secretUse } from './functionConnections'
import type { FunctionApp, FunctionRelease } from './types'
import { useFunctionConnectionWrites } from './useFunctionConnectionWrites'

const hasTimer = (release: FunctionRelease | null) =>
  Boolean(release?.spec.handlers.some(({ trigger }) => trigger.type === 'timer'))

/**
 * Removes the access of a function. An instance that starts without its Secret cannot run, so the access goes only
 * when no release needs it, or after a warning.
 */
export function FunctionDisconnectQuestion({
  app,
  source,
  connection,
  parts,
  broken,
  release,
  live,
  waits,
  canConfigure,
  onChanged,
  onClose,
  onWait,
  onRemoved,
}: {
  app: FunctionApp
  source: ConnectionSource
  connection: ConnectedResource
  parts: RemovableParts
  broken: readonly BoundVariable[]
  /** The newest release. */
  release: FunctionRelease
  live: FunctionRelease | null
  /** Whether this page waits already to remove the access. */
  waits: boolean
  /** Whether the variables can be removed too. */
  canConfigure: boolean
  onChanged: () => Promise<unknown>
  onClose: () => void
  onWait: (wait: WaitingDisconnection) => void
  onRemoved: () => void
}) {
  const { notifications } = useAppServices()
  const writes = useFunctionConnectionWrites(
    source,
    parts.networks.length + parts.secrets.length > 0,
    onChanged,
  )
  const called = connection.name ?? connection.id
  const secretIds = parts.secrets.map(({ secret }) => secret.id)
  const affected = connection.variables.filter(({ referenceId }) => secretIds.includes(referenceId))
  // The server refuses to save the function while such a variable stays.
  const others = affected.length
    ? broken.filter(({ name }) => !affected.some((variable) => variable.name === name))
    : []
  const use = secretUse(release, live, secretIds)
  const keeps = affected.length > 0 && !canConfigure
  const removes = affected.length > 0 && canConfigure
  const afterRelease =
    (removes && live !== null && secretUse(live, null, secretIds) === 'newest') ||
    (use === 'starting' && !waits)
  /** The live release loses what it needs. */
  const now = !affected.length && (use === 'live' || (use === 'starting' && waits))
  const reads = connection.type === secretType ? `read ${called}` : `reach ${called}`
  const copied = connection.networks.length > 0 && parts.networks.length > 0
  return (
    <ConfirmationDialog
      title={`Disconnect ${called}${now ? ' now' : ''}?`}
      confirmLabel={now ? 'Disconnect now' : 'Disconnect'}
      busy={writes.busy}
      failure={
        writes.error
          ? `${connectionRefusal(writes.error)}${
              writes.done.includes('variables')
                ? ' The release without the variables is starting already. Disconnect again to remove the rest.'
                : ''
            }`
          : null
      }
      onCancel={() => {
        writes.clearError()
        onClose()
      }}
      onConfirm={() => {
        const removed = {
          networkIds: parts.networks.map(({ id }) => id),
          secretIds,
          // What the question names, and nothing else.
          variables: [...affected, ...others].map(({ name }) => name),
        }
        writes.disconnect(
          removed,
          keeps ? 'keepVariables' : now ? 'now' : 'afterRelease',
          (waitsFor) => {
            onClose()
            if (waitsFor === undefined) {
              onRemoved()
              notifications.publish(`${called} is disconnected from ${app.name}.`)
            } else onWait({ id: connection.id, called, parts: removed, release: waitsFor })
          },
        )
      }}
    >
      {removes && (
        <>
          <p>Release {release.revisionNumber + 1} starts without these variables:</p>
          <Names variables={affected} />
          {others.length > 0 && (
            <>
              <p>It also starts without these, which name a secret that it cannot read:</p>
              <Names variables={others} />
            </>
          )}
        </>
      )}
      {afterRelease ? (
        <p>
          When release {removes ? release.revisionNumber + 1 : release.revisionNumber} is live, this
          page removes the access, and {app.name} cannot {reads} any more. Keep the page of{' '}
          {app.name} open until then. If the release fails, {called} stays connected.
        </p>
      ) : (
        <p>
          {app.name} cannot {reads} any more. {called} itself stays.
        </p>
      )}
      {(now || keeps) && (
        <Notice tone="warning">
          {keeps ? (
            <>
              <p>
                These variables stay, because{' '}
                {app.gitOps
                  ? 'Git manages the function'
                  : 'your access does not allow changing the function'}
                . Without the secret no new instance can start, and until they are removed
                {app.gitOps ? ' in Git' : ''}, vPole refuses every change of the function.
              </p>
              <Names variables={affected} />
            </>
          ) : (
            <p>
              Release {live!.revisionNumber} is live and still reads its secrets. Without them no
              new instance of it can start, so {app.name} can stop answering.
            </p>
          )}
        </Notice>
      )}
      <p>
        {parts.networks.length > 0 &&
          `The network access ${afterRelease ? 'then closes' : 'closes'} at once. `}
        {parts.secrets.length > 0 &&
          'An instance that runs keeps the values of secrets that it has already read until it stops. '}
        {(hasTimer(live) || hasTimer(release)) &&
          'Runs of older releases that vPole still repeats lose the access too.'}
      </p>
      {copied && (
        <p>
          {connection.copied?.length
            ? `Copied values stay, for example ${connection.copied[0]}. Remove them in Configuration if the code does not need them.`
            : 'Values that were copied from it, such as the host and the port, stay in Configuration.'}
        </p>
      )}
      <ClosingNetworks networks={parts.networks} />
      <Remaining connection={connection} parts={parts} />
    </ConfirmationDialog>
  )
}
