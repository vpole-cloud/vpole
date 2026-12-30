// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useEffectEvent, useState, type ReactNode } from 'react'
import { fetchResourceDeploymentSet } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, Notice } from '../../ui/components'
import {
  ConnectResource,
  type ConnectResourceProps,
  type SourceVariables,
} from '../connections/ConnectResource'
import { ConnectionsSection, Names, UnavailableVariables } from '../connections/ConnectionsSection'
import type { ConnectedResource, ConnectionSource } from '../connections/model'
import { removableParts } from '../connections/removable'
import { useConnectionReads } from '../connections/useConnectionReads'
import { resourceDeploymentPermissions } from '../operations/permissions'
import {
  connectionRefusal,
  functionConnections,
  hasVariable,
  newestRelease,
  rowProblems,
  secretUse,
  sourceOf,
} from './functionConnections'
import { FunctionDisconnectQuestion } from './FunctionDisconnectQuestion'
import { functionType } from './pages'
import type { FunctionDetails, FunctionRelease } from './types'
import { useFunctionConnectionWrites, type DisconnectParts } from './useFunctionConnectionWrites'

/** A disconnection that waits for a release. It lives only in this page: after a reload the reader decides again. */
export interface WaitingDisconnection {
  id: string
  called: string
  parts: DisconnectParts
  /** The release that has to become live before. */
  release: number
}

/** What the function uses: the list, and the form of one entry when `item` names it. */
export function FunctionConnections({
  details,
  releases,
  item,
  active,
  mayWrite,
  canConfigure,
  onDirtyChange,
  onChanged,
}: {
  details: FunctionDetails
  /** Newest first. */
  releases: readonly FunctionRelease[]
  /** `new`, or the ID of a connected resource. */
  item?: string
  active: boolean
  /** Whether the access of the reader allows changes, whatever the state of the function. */
  mayWrite: boolean
  canConfigure: boolean
  onDirtyChange: (dirty: boolean) => void
  onChanged: () => Promise<unknown>
}) {
  const release = newestRelease(details.functionApp, releases)
  if (!release)
    return (
      <p>
        {details.functionApp.revision > 0
          ? 'The variables are in the newest release, and this page could not read it yet.'
          : 'This function has no release yet. Connect it after its first one.'}
      </p>
    )
  return (
    <Connections
      details={details}
      release={release}
      item={item}
      active={active}
      mayWrite={mayWrite}
      canConfigure={canConfigure}
      onDirtyChange={onDirtyChange}
      onChanged={onChanged}
    />
  )
}

function Connections({
  details,
  release,
  item,
  active,
  mayWrite,
  canConfigure,
  onDirtyChange,
  onChanged,
}: Omit<Parameters<typeof FunctionConnections>[0], 'releases'> & { release: FunctionRelease }) {
  const { functionApp: app, activeRevision: live, pendingRevision } = details
  const { api, notifications, tenant } = useAppServices()
  const { credential } = useApiScope(api)
  const { resourceGroupId } = app
  // Only the deployment tells the isolation scope.
  const deployment = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'deployment', app.id],
    active,
    enabled: tenant.can(resourceDeploymentPermissions.read, { resourceGroupId }),
    resourceGroupId,
    load: (signal) =>
      fetchResourceDeploymentSet(
        api.baseUrl,
        functionType,
        app.id,
        credential(),
        api.tenantId,
        signal,
      ),
  })
  const source = sourceOf(app, deployment.resource?.[0]?.isolationScopeId ?? undefined)
  const locked = app.gitOps
    ? 'Git manages this function. Change its connections in Git.'
    : app.status === 'Deleting'
      ? 'This function is being deleted.'
      : !mayWrite
        ? 'Your access does not allow changing the connections of this function.'
        : undefined
  // A disconnection that waits needs the current access also while another section is open.
  const { known, seesAll, failure, refresh } = useConnectionReads(source, active, (reads) =>
    functionConnections(release, reads),
  )
  // As it was when the question opened, because it can leave the list before the question is answered.
  const [asked, setAsked] = useState<ConnectedResource | null>(null)
  const [forgetting, setForgetting] = useState(false)
  const [waits, setWaits] = useState<readonly WaitingDisconnection[]>([])
  /** Why a disconnection that waited ended without removing anything. */
  const [ended, setEnded] = useState<string | null>(null)
  const writes = useFunctionConnectionWrites(source, canConfigure, onChanged)
  const { connections = [], broken = [] } = known ?? {}
  const asking = asked && (connections.find(({ id }) => id === asked.id) ?? asked)
  const starting = pendingRevision?.revisionNumber
  const waitsNoMore = (id: string) => setWaits((all) => all.filter((wait) => wait.id !== id))

  const describe = (connection: ConnectedResource) => {
    const called = connection.name ?? connection.id
    const use = secretUse(
      release,
      live,
      connection.secrets.map(({ secret }) => secret.id),
    )
    const waiting = waits.find(({ id }) => id === connection.id)
    const next = `Release ${waiting?.release ?? release.revisionNumber}`
    const note = waiting
      ? `${next} is starting. ${called} stays connected until it is live. Keep the page of ${app.name} open: it removes the access then.`
      : use === 'starting'
        ? `${next} is starting without its secrets. ${called} stays connected, because release ${live!.revisionNumber} is still live and needs it.`
        : use === 'live'
          ? `${next} failed. ${called} stays connected, because release ${live!.revisionNumber} is still live and needs it.`
          : undefined
    return {
      note,
      disconnectLabel: waiting ? 'Disconnect now' : undefined,
      // Its variables are a change of the function, which has to wait for the release that starts.
      disconnectOff: Boolean(starting && canConfigure && use === 'newest'),
    }
  }

  return (
    <>
      <ConnectionsSection
        source={source}
        viewId="functions"
        item={item}
        active={active}
        connections={known?.connections}
        seesAll={seesAll}
        failure={failure}
        locked={locked}
        describe={describe}
        onRefresh={refresh}
        onDisconnect={(connection) => {
          setEnded(null)
          setAsked(connection)
        }}
        onDirtyChange={onDirtyChange}
        notices={
          <>
            {ended && (
              <Notice tone="warning">
                {ended} <Button onClick={() => setEnded(null)}>Close</Button>
              </Notice>
            )}
            {starting && canConfigure && (
              <p className="field__hint">
                Release {starting} is starting. You can change variables when it is live or has
                failed.
              </p>
            )}
            {broken.length > 0 && (
              <UnavailableVariables
                variables={broken}
                onRemove={canConfigure && !starting ? () => setForgetting(true) : undefined}
              >
                {broken.length === 1 ? 'This variable names' : 'These variables name'} a secret that
                is gone or that the function may not read. Until{' '}
                {broken.length === 1 ? 'it is' : 'they are'} removed
                {app.gitOps ? ' in Git' : ''}, vPole refuses every change of the function.
              </UnavailableVariables>
            )}
          </>
        }
        form={(form) => (
          <ConnectFunction
            {...form}
            source={source}
            release={release}
            connections={connections}
            broken={broken}
            blocked={
              starting
                ? `Release ${starting} is starting. You can save variables when it is live or has failed.`
                : undefined
            }
            onChanged={onChanged}
          />
        )}
      />
      {waits.map((wait) => (
        <DisconnectWhenLive
          key={wait.id}
          wait={wait}
          source={source}
          release={release}
          live={live}
          onChanged={onChanged}
          onWait={(next) =>
            setWaits((all) =>
              all.map((one) => (one.id === wait.id ? { ...one, release: next } : one)),
            )
          }
          onEnd={(problem) => {
            waitsNoMore(wait.id)
            if (problem) setEnded(`${wait.called} is still connected. ${problem}`)
            else notifications.publish(`${wait.called} is disconnected from ${app.name}.`)
          }}
        />
      ))}
      {asked && asking && (
        <FunctionDisconnectQuestion
          app={app}
          source={source}
          connection={asking}
          // What the question named when it opened, also after the entry changes.
          parts={removableParts(asked, source, tenant)}
          broken={broken}
          release={release}
          live={live}
          waits={waits.some(({ id }) => id === asking.id)}
          canConfigure={canConfigure}
          onChanged={onChanged}
          onClose={() => setAsked(null)}
          onWait={(wait) => setWaits((all) => [...all.filter(({ id }) => id !== wait.id), wait])}
          onRemoved={() => waitsNoMore(asking.id)}
        />
      )}
      {forgetting && broken.length > 0 && canConfigure && (
        <ConfirmationDialog
          title={broken.length === 1 ? 'Remove the variable?' : 'Remove the variables?'}
          confirmLabel={broken.length === 1 ? 'Remove variable' : 'Remove variables'}
          busy={writes.busy}
          failure={writes.error ? connectionRefusal(writes.error) : null}
          onCancel={() => {
            writes.clearError()
            setForgetting(false)
          }}
          onConfirm={() =>
            writes.forget(broken, () => {
              setForgetting(false)
              notifications.publish(
                `The variables are removed, and a new release of ${app.name} starts now.`,
              )
            })
          }
        >
          <p>A new release of {app.name} starts without:</p>
          <Names variables={broken} />
        </ConfirmationDialog>
      )}
    </>
  )
}

/** Removes the access when no release needs it any more. It ends when the release fails or takes the Secret again. */
function DisconnectWhenLive({
  wait,
  source,
  release,
  live,
  onChanged,
  onWait,
  onEnd,
}: {
  wait: WaitingDisconnection
  source: ConnectionSource
  release: FunctionRelease
  live: FunctionRelease | null
  onChanged: () => Promise<unknown>
  onWait: (release: number) => void
  /** `problem` says why nothing was removed. */
  onEnd: (problem?: string) => void
}): ReactNode {
  const writes = useFunctionConnectionWrites(source, true, onChanged)
  // The page may not have read the new release yet.
  const use =
    release.revisionNumber < wait.release
      ? 'starting'
      : secretUse(release, live, wait.parts.secretIds)
  const finish = useEffectEvent(() =>
    writes.disconnect(
      // Nobody agreed to remove another variable.
      { ...wait.parts, variables: [] },
      'afterRelease',
      (waitsFor) => (waitsFor === undefined ? onEnd() : onWait(waitsFor)),
      (error) => onEnd(connectionRefusal(error)),
    ),
  )
  useEffect(() => {
    if (use !== 'starting') finish()
  }, [use])
  return null
}

/** The form with the commands of a function. */
function ConnectFunction({
  source,
  release,
  onChanged,
  ...form
}: Omit<ConnectResourceProps, 'variables' | 'writes' | 'rollout' | 'started' | 'saveLabel'> & {
  opened: ConnectedResource | undefined
  release: FunctionRelease
  onChanged: () => Promise<unknown>
}) {
  const writes = useFunctionConnectionWrites(source, true, onChanged)
  const { environmentVariables, secretReferences } = release.spec.configuration
  const variables: SourceVariables = {
    taken: new Set([...Object.keys(environmentVariables), ...Object.keys(secretReferences)]),
    problems: (rows, own, valueOf) => rowProblems(release, rows, own, valueOf),
    has: (row, valueOf) => hasVariable(release, row, valueOf),
  }
  return (
    <ConnectResource
      {...form}
      source={source}
      variables={variables}
      writes={{ ...writes, refusal: connectionRefusal }}
      rollout={`Release ${release.revisionNumber + 1} starts, and the live one stays until it is ready`}
      started={`a new release of ${source.name} starts now`}
      saveLabel="Save and roll out"
    />
  )
}
