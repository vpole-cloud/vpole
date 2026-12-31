// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog } from '../../ui/components'
import {
  ConnectResource,
  type ConnectResourceProps,
  type SourceVariables,
} from '../connections/ConnectResource'
import {
  ConnectionsSection,
  LostToARestore,
  Names,
  UnavailableVariables,
} from '../connections/ConnectionsSection'
import { suspendedVariables, type ConnectedResource } from '../connections/model'
import { removableParts } from '../connections/removable'
import { useConnectionReads } from '../connections/useConnectionReads'
import {
  brokenConsequence,
  mostBoundVariables,
  rowProblems,
  serviceConnections,
  sourceOf,
} from './connections'
import { DisconnectQuestion } from './DisconnectQuestion'
import { webServicePermissions } from './permissions'
import type { WebService } from './types'
import { connectionRefusal, useConnectionWrites } from './useConnectionWrites'

/** What the service uses: the list, and the form of one entry when `item` names it. */
export function WebServiceConnections({
  service,
  item,
  active,
  onDirtyChange,
  onChanged,
}: {
  service: WebService
  /** `new`, or the ID of a connected resource. */
  item?: string
  active: boolean
  onDirtyChange: (dirty: boolean) => void
  onChanged: () => Promise<unknown>
}) {
  const { notifications, tenant } = useAppServices()
  const { name, gitOps, resourceGroupId } = service
  const mayWrite = tenant.can(webServicePermissions.write, { resourceGroupId })
  // As for the settings: Git owns them, and before the first image there is nothing to change.
  const locked = gitOps
    ? 'Git manages this service. Change its connections in Git.'
    : service.lifecycle === 'Deleting'
      ? 'This service is being deleted.'
      : !mayWrite
        ? 'Your access does not allow changing the connections of this service.'
        : service.spec.image === null
          ? 'This service has no image yet. Connect it after its first build.'
          : undefined
  const canConfigure = !locked
  const source = sourceOf(service)
  const { known, seesAll, failure, refresh } = useConnectionReads(source, active, (reads) =>
    serviceConnections(service, reads),
  )
  // As it was when the question opened, because it can leave the list before the question is answered.
  const [asked, setAsked] = useState<ConnectedResource | null>(null)
  const [forgetting, setForgetting] = useState<'broken' | 'unknown' | null>(null)
  const writes = useConnectionWrites(service, { allowed: canConfigure, seesAll }, onChanged)
  const { connections = [], broken = [], unknown = [] } = known ?? {}
  const suspended = suspendedVariables(broken, connections)
  const gone = broken.filter((variable) => !suspended.includes(variable))
  const disconnecting = asked && (connections.find(({ id }) => id === asked.id) ?? asked)
  // The server checks all variables together, so an unknown one cannot go while a broken one stays.
  const forgotten = forgetting === 'broken' ? broken : [...broken, ...unknown]
  return (
    <>
      <ConnectionsSection
        source={source}
        viewId="web-services"
        item={item}
        active={active}
        connections={known?.connections}
        seesAll={seesAll}
        failure={failure}
        locked={locked}
        onRefresh={refresh}
        onDisconnect={setAsked}
        onDirtyChange={onDirtyChange}
        notices={
          <>
            {gone.length > 0 && (
              <UnavailableVariables
                variables={gone}
                onRemove={canConfigure ? () => setForgetting('broken') : undefined}
              >
                {gone.length === 1 ? 'This variable names' : 'These variables name'} a connection or
                a secret that is not there any more. {brokenConsequence(service, gone.length)}
              </UnavailableVariables>
            )}
            {suspended.length > 0 && (
              <UnavailableVariables
                variables={suspended}
                onRemove={canConfigure ? () => setForgetting('broken') : undefined}
              >
                {suspended.length === 1 ? 'This variable uses' : 'These variables use'} a suspended
                connection. Restore its resource to keep {suspended.length === 1 ? 'it' : 'them'}.{' '}
                {brokenConsequence(service, suspended.length, true)}
              </UnavailableVariables>
            )}
            {unknown.length > 0 && (
              <UnavailableVariables
                variables={unknown}
                onRemove={canConfigure ? () => setForgetting('unknown') : undefined}
              >
                The connection of {unknown.length === 1 ? 'this variable' : 'these variables'} does
                not exist any more, or you may not see it.
              </UnavailableVariables>
            )}
          </>
        }
        form={(form) => (
          <ConnectService
            {...form}
            service={service}
            connections={connections}
            broken={broken}
            seesAll={seesAll}
            onChanged={onChanged}
          />
        )}
      />
      {asked && disconnecting && (
        <DisconnectQuestion
          service={service}
          connection={disconnecting}
          // An accepted deletion makes the current row not removable, and the question still has to end.
          parts={removableParts(asked, source, tenant)}
          broken={broken}
          suspended={suspended}
          canConfigure={canConfigure}
          seesAll={seesAll}
          onChanged={onChanged}
          onClose={() => setAsked(null)}
        />
      )}
      {forgetting && forgotten.length > 0 && canConfigure && (
        <ConfirmationDialog
          title={forgotten.length === 1 ? 'Remove the variable?' : 'Remove the variables?'}
          confirmLabel={forgotten.length === 1 ? 'Remove variable' : 'Remove variables'}
          busy={writes.busy}
          failure={
            writes.error
              ? `${connectionRefusal(writes.error)}${
                  forgetting === 'broken' && unknown.length
                    ? ` ${unknown.map((variable) => variable.name).join(', ')} can be the reason. Cancel, and remove ${unknown.length === 1 ? 'it' : 'them'} from the other notice: that removes these too.`
                    : ''
                }`
              : null
          }
          onCancel={() => {
            writes.clearError()
            setForgetting(null)
          }}
          onConfirm={() =>
            void writes.forget(forgotten, () => {
              setForgetting(null)
              notifications.publish(`The variables are removed, and ${name} rolls out now.`)
            })
          }
        >
          <p>{name} rolls out a new release without:</p>
          <Names variables={forgotten} />
          <LostToARestore suspended={suspended} />
          {forgetting === 'unknown' && (
            <p>
              If the connection of {unknown.map((variable) => variable.name).join(', ')} exists and
              you may not see it, the application loses its values.
            </p>
          )}
        </ConfirmationDialog>
      )}
    </>
  )
}

/** The form with the commands of a service. */
function ConnectService({
  service,
  seesAll,
  onChanged,
  ...form
}: Omit<
  ConnectResourceProps,
  'source' | 'variables' | 'writes' | 'rollout' | 'started' | 'saveLabel'
> & {
  opened: ConnectedResource | undefined
  service: WebService
  seesAll: boolean
  onChanged: () => Promise<unknown>
}) {
  const writes = useConnectionWrites(service, { allowed: true, seesAll }, onChanged)
  const {
    environmentVariables,
    connectionEnvironmentReferences = {},
    secretEnvironmentReferences = {},
  } = service.spec.config
  const bound = [
    ...Object.keys(connectionEnvironmentReferences),
    ...Object.keys(secretEnvironmentReferences),
  ]
  const variables: SourceVariables = {
    taken: new Set([...Object.keys(environmentVariables), ...bound]),
    problems: (rows, own) => rowProblems(service, rows, own),
    tooMany: (rows, own) =>
      bound.length - own.size + rows.length > mostBoundVariables
        ? `A service can have up to ${mostBoundVariables} variables from connections and secrets.`
        : undefined,
  }
  const replicas = service.placement?.fixedReplicas ?? 1
  return (
    <ConnectResource
      {...form}
      source={sourceOf(service)}
      variables={variables}
      started={`${service.name} rolls out now`}
      saveLabel="Save and roll out"
      writes={{ ...writes, refusal: connectionRefusal }}
      rollout={
        replicas === 1
          ? '1 instance is replaced'
          : `${replicas} instances are replaced, one after another`
      }
    />
  )
}
