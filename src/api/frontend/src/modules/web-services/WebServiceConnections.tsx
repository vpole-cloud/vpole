// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState, type ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, EmptyState, Notice, StatusBadge } from '../../ui/components'
import { secretPermissions } from '../secrets/permissions'
import { ConnectResource } from './ConnectResource'
import {
  brokenConsequence,
  connectableKinds,
  connectionState,
  secretType,
  type BoundVariable,
  type ServiceConnection,
} from './connections'
import { DisconnectQuestion } from './DisconnectQuestion'
import { webServiceType } from './pages'
import { resourceConnectionPermissions, webServicePermissions } from './permissions'
import type { WebService } from './types'
import { connectionRefusal, useConnectionWrites } from './useConnectionWrites'
import { useServiceConnections } from './useServiceConnections'

const newItem = 'new'
const kindOf = (type: string) =>
  type === secretType ? 'Secret' : (connectableKinds[type]?.label ?? type)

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
  const { navigation, notifications, resourceTypes, tenant } = useAppServices()
  const { id, name, gitOps, resourceGroupId } = service
  const inGroup = { resourceGroupId }
  // As for the settings: Git owns them, and before the first image there is nothing to change.
  const canConfigure =
    tenant.can(webServicePermissions.write, inGroup) &&
    !gitOps &&
    service.lifecycle !== 'Deleting' &&
    service.spec.image !== null
  const { known, seesAll, failure, refresh } = useServiceConnections(service, active)
  const removable = (connection: ServiceConnection) => {
    const may = (group: string) =>
      tenant.can(resourceConnectionPermissions.delete, { resourceGroupId: group })
    return {
      networks: connection.networks.filter(
        (network) =>
          !network.gitOps &&
          network.status !== 'Deleting' &&
          may(network.sourceResourceGroupId) &&
          may(network.destinationResourceGroupId),
      ),
      secrets: connection.secrets.filter(
        ({ binding }) => !binding.gitOps && tenant.can(secretPermissions.write, inGroup),
      ),
    }
  }
  // As it was when the question opened, because it can leave the list before the question is answered.
  const [asked, setAsked] = useState<ServiceConnection | null>(null)
  const [forgetting, setForgetting] = useState<'broken' | 'unknown' | null>(null)
  const writes = useConnectionWrites(service, { allowed: canConfigure, seesAll }, onChanged)

  // The form stays while the reader looks at the list or at another section, so nothing typed gets lost.
  const [formItem, setFormItem] = useState<string | null>(item ?? null)
  const [dirty, setDirty] = useState(false)
  if (item && item !== formItem && !dirty) setFormItem(item)
  if (!item && formItem && !dirty) setFormItem(null)
  const reportDirty = useCallback(
    (next: boolean) => {
      setDirty(next)
      onDirtyChange(next)
    },
    [onDirtyChange],
  )
  const list = navigation.href('web-services', id, 'connections')
  const address = (entry: string) => navigation.href('web-services', id, 'connections', entry)
  const openList = () =>
    navigation.openResource(
      { resourceTypeId: webServiceType, resourceId: id, section: 'connections' },
      { replace: true },
    )

  const { connections = [], broken = [], unknown = [] } = known ?? {}
  const disconnecting = asked && (connections.find(({ id }) => id === asked.id) ?? asked)
  const forgotten = forgetting === 'broken' ? broken : unknown
  const opened = formItem && formItem !== newItem ? formItem : null
  const openedConnection = connections.find((connection) => connection.id === opened)

  if (!known)
    return failure ? (
      <EmptyState title="The connections could not be loaded" error>
        <p>{failure}</p>
        <Button onClick={() => void refresh()}>Try again</Button>
      </EmptyState>
    ) : (
      <p role="status">Loading connections…</p>
    )
  const otherForm = item && formItem && item !== formItem
  return (
    <>
      {failure && (
        <Notice tone="error">
          {failure} The last known state is shown.{' '}
          <Button onClick={() => void refresh()}>Try again</Button>
        </Notice>
      )}
      {(!item || otherForm) && (
        <section className="panel service-connections" aria-label="Connections">
          <div className="panel__header">
            <h2 className="panel__title">Connections</h2>
            {canConfigure && !dirty && (
              <a className="button button--primary" href={address(newItem)}>
                Connect a resource
              </a>
            )}
          </div>
          {dirty && formItem && (
            <Notice>
              A connection has changes that are not saved.{' '}
              <a href={address(formItem)}>Continue with it</a>{' '}
              <Button
                onClick={() => {
                  reportDirty(false)
                  setFormItem(null)
                  if (item) openList()
                }}
              >
                Discard them
              </Button>
            </Notice>
          )}
          {broken.length > 0 && (
            <Unavailable
              variables={broken}
              onRemove={canConfigure ? () => setForgetting('broken') : undefined}
            >
              {broken.length === 1 ? 'This variable names' : 'These variables name'} a connection or
              a secret that is not there any more. {brokenConsequence(service, broken.length)}
            </Unavailable>
          )}
          {unknown.length > 0 && (
            <Unavailable
              variables={unknown}
              onRemove={canConfigure ? () => setForgetting('unknown') : undefined}
            >
              The connection of {unknown.length === 1 ? 'this variable' : 'these variables'} does
              not exist any more, or you may not see it.
            </Unavailable>
          )}
          {connections.length > 0 ? (
            <ul className="service-connections__list" aria-label="Connected resources">
              {connections.map((connection) => {
                const { label, tone, detail, incomplete } = connectionState(
                  connection,
                  service.placement,
                )
                const parts = removable(connection)
                const called = connection.name ?? connection.id
                const git =
                  connection.networks.some(({ gitOps: status }) => status) ||
                  connection.secrets.some(({ binding }) => binding.gitOps)
                const leaves = connection.networks.some(({ status }) => status === 'Deleting')
                return (
                  <li key={connection.id}>
                    <div>
                      {resourceTypes.some(({ id: type }) => type === connection.type) ? (
                        <a
                          href={navigation.resourceHref({
                            resourceTypeId: connection.type,
                            resourceId: connection.id,
                          })}
                        >
                          {called}
                        </a>
                      ) : (
                        <strong>{called}</strong>
                      )}
                      <p>{kindOf(connection.type)}</p>
                    </div>
                    <div>
                      <StatusBadge tone={tone}>{label}</StatusBadge>
                      {connection.variables.length > 0 ? (
                        <Names variables={connection.variables} />
                      ) : (
                        <p>No variables use it.</p>
                      )}
                      {detail && <p>{detail}</p>}
                      {connection.networks.flatMap(({ targets }) =>
                        targets.map(({ host, port }) => (
                          <p key={`${host}:${port}`}>
                            Address <code>{`${host}:${port}`}</code>
                          </p>
                        )),
                      )}
                      {git && <p>Managed by GitOps.</p>}
                    </div>
                    <div className="row-actions">
                      {canConfigure && !dirty && !leaves && (
                        <a
                          className={incomplete ? 'button button--primary' : 'button'}
                          href={address(connection.id)}
                          aria-label={`${incomplete ? 'Finish' : 'Edit'} ${called}`}
                        >
                          {incomplete ? 'Finish' : 'Edit'}
                        </a>
                      )}
                      {parts.networks.length + parts.secrets.length > 0 && (
                        <Button
                          aria-label={`Disconnect ${called}`}
                          onClick={() => setAsked(connection)}
                        >
                          Disconnect
                        </Button>
                      )}
                    </div>
                  </li>
                )
              })}
            </ul>
          ) : (
            <p>This service uses no other resource.</p>
          )}
          <p className="field__hint">
            Inside the cluster, the service can reach only the resources in this list. “Connected”
            means that the cluster opened the way and delivered the secrets; vPole does not check
            whether the application uses them.
          </p>
        </section>
      )}
      {formItem && (
        <div hidden={!item || Boolean(otherForm)}>
          {!canConfigure ? (
            <EmptyState
              title={
                gitOps
                  ? 'Git manages this service. Change its connections in Git.'
                  : 'Your access does not allow changing the connections of this service.'
              }
            >
              <a href={list}>All connections</a>
            </EmptyState>
          ) : opened && !openedConnection && !dirty ? (
            <EmptyState
              title={
                seesAll
                  ? 'This connection does not exist any more.'
                  : 'This connection does not exist any more, or you may not see it.'
              }
            >
              <a href={list}>All connections</a>
            </EmptyState>
          ) : (
            <ConnectResource
              key={formItem}
              service={service}
              connections={connections}
              opened={openedConnection}
              broken={broken}
              seesAll={seesAll}
              active={active && Boolean(item)}
              onDirtyChange={reportDirty}
              onChanged={onChanged}
              onDone={(message) => {
                reportDirty(false)
                openList()
                // Opening a page clears the last message.
                notifications.publish(message)
              }}
              onCancel={() => {
                reportDirty(false)
                openList()
              }}
            />
          )}
        </div>
      )}
      {asked && disconnecting && (
        <DisconnectQuestion
          service={service}
          connection={disconnecting}
          // An accepted deletion makes the current row not removable, and the question still has to end.
          parts={removable(asked)}
          broken={broken}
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
          failure={writes.error ? connectionRefusal(writes.error) : null}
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
          {forgetting === 'unknown' && (
            <p>
              If their connection exists and you may not see it, the application loses its values.
            </p>
          )}
        </ConfirmationDialog>
      )}
    </>
  )
}

export function Names({ variables }: { variables: readonly BoundVariable[] }) {
  return (
    <ul className="variable-names" aria-label="Variables">
      {variables.map(({ name }) => (
        <li key={name}>
          <code>{name}</code>
        </li>
      ))}
    </ul>
  )
}

/** Variables whose connection is not in the list. */
function Unavailable({
  variables,
  onRemove,
  children,
}: {
  variables: readonly BoundVariable[]
  onRemove?: () => void
  children: ReactNode
}) {
  return (
    <Notice tone="warning">
      <p>{children}</p>
      <Names variables={variables} />
      {onRemove && (
        <Button onClick={onRemove}>
          {variables.length === 1 ? 'Remove the variable' : 'Remove the variables'}
        </Button>
      )}
    </Notice>
  )
}
