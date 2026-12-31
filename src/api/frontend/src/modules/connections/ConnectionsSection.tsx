// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Fragment, useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice, StatusBadge } from '../../ui/components'
import type { FormState } from './ConnectResource'
import {
  connectableKinds,
  connectionState,
  secretType,
  type BoundVariable,
  type ConnectedResource,
  type ConnectionSource,
} from './model'
import { removableParts } from './removable'
import './connections.css'

const newItem = 'new'
const kindOf = (type: string) =>
  type === secretType ? 'Secret' : (connectableKinds[type]?.label ?? type)

/** What a form of the section gets. */
export interface ConnectionForm {
  /** The connection that it changes. Without one it connects another resource. */
  opened: ConnectedResource | undefined
  active: boolean
  onStateChange: (state: FormState) => void
  onDone: (message: string) => void
  onCancel: () => void
  listHref: string
}

/** Its key starts the form again. */
const FormSlot = ({
  form,
  ...props
}: ConnectionForm & { form: (props: ConnectionForm) => ReactNode }) => form(props)

/** What an application uses: the list, and the form of one entry when `item` names it. */
export function ConnectionsSection({
  source,
  viewId,
  item,
  active,
  connections,
  seesAll,
  failure,
  locked,
  describe,
  notices,
  form,
  onRefresh,
  onDisconnect,
  onDirtyChange,
}: {
  source: ConnectionSource
  /** The view with the page of the application. */
  viewId: string
  /** `new`, or the ID of a connected resource. */
  item?: string
  active: boolean
  /** Undefined until they are read. */
  connections: readonly ConnectedResource[] | undefined
  seesAll: boolean
  failure: string
  /** Why the reader cannot connect anything. */
  locked: string | undefined
  /** What the list says about one connection beside its state. */
  describe?: (connection: ConnectedResource) => {
    note?: string
    disconnectLabel?: string
    disconnectOff?: boolean
  }
  /** What the reader has to know before the list. */
  notices?: ReactNode
  form: (form: ConnectionForm) => ReactNode
  onRefresh: () => Promise<unknown>
  onDisconnect: (connection: ConnectedResource) => void
  onDirtyChange: (dirty: boolean) => void
}) {
  const { navigation, notifications, resourceTypes, tenant } = useAppServices()
  const address = (entry?: string) => navigation.href(viewId, source.id, 'connections', entry)

  // The form stays while the reader looks at the list or at another section, so nothing typed gets lost.
  const [formItem, setFormItem] = useState<string | null>(item ?? null)
  const [formState, setFormState] = useState<FormState>('clean')
  const [round, setRound] = useState(0)
  const dirty = formState !== 'clean'
  if (item && item !== formItem && !dirty) setFormItem(item)
  if (!item && formItem && !dirty) setFormItem(null)
  const reportState = useCallback(
    (next: FormState) => {
      setFormState(next)
      onDirtyChange(next !== 'clean')
    },
    [onDirtyChange],
  )
  const formShown = useRef(false)
  useEffect(() => {
    formShown.current = active && Boolean(item)
  })
  const list = address()
  const openList = () =>
    navigation.openResource(
      { resourceTypeId: source.type, resourceId: source.id, section: 'connections' },
      { replace: true },
    )

  /** Drops what the form holds. A reader who went to another section meanwhile stays there. */
  const closeForm = () => {
    reportState('clean')
    setFormItem(null)
    setRound((current) => current + 1)
    if (formShown.current) openList()
  }

  const opened = formItem && formItem !== newItem ? formItem : null
  const openedConnection = connections?.find((connection) => connection.id === opened)

  if (!connections)
    return failure ? (
      <EmptyState title="The connections could not be loaded" error>
        <p>{failure}</p>
        <Button onClick={() => void onRefresh()}>Try again</Button>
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
          <Button onClick={() => void onRefresh()}>Try again</Button>
        </Notice>
      )}
      {(!item || otherForm) && (
        <section className="panel used-connections" aria-label="Connections">
          <div className="panel__header">
            <h2 className="panel__title">Connections</h2>
            {!locked && !dirty && (
              <a className="button button--primary" href={address(newItem)}>
                Connect a resource
              </a>
            )}
          </div>
          {dirty && formItem && (
            <Notice>
              {formState === 'saving'
                ? 'A connection is being saved.'
                : 'A connection has changes that are not saved.'}{' '}
              <a href={address(formItem)}>
                {formState === 'saving' ? 'Go back to it' : 'Continue with it'}
              </a>{' '}
              {formState === 'dirty' && <Button onClick={closeForm}>Discard them</Button>}
            </Notice>
          )}
          {notices}
          {connections.length > 0 ? (
            <ul className="used-connections__list" aria-label="Connected resources">
              {connections.map((connection) => {
                const { label, tone, detail, incomplete } = connectionState(connection, source)
                const parts = removableParts(connection, source, tenant)
                const called = connection.name ?? connection.id
                const {
                  note,
                  disconnectLabel = 'Disconnect',
                  disconnectOff,
                } = describe?.(connection) ?? {}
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
                      ) : source.copies ? (
                        // Values of a resource can be copied in a way that nobody recognises.
                        connection.secrets.length > 0 &&
                        !note && <p>No variable reads its secrets.</p>
                      ) : (
                        <p>No variables use it.</p>
                      )}
                      {Boolean(connection.copied?.length) && (
                        <p>
                          {connection.copied!.map((name, index) => (
                            <Fragment key={name}>
                              {index > 0 && ', '}
                              <code>{name}</code>
                            </Fragment>
                          ))}{' '}
                          {connection.copied!.length === 1 ? 'has a copy' : 'have copies'} of its
                          host.
                        </p>
                      )}
                      {note && <p>{note}</p>}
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
                      {!locked && !dirty && !leaves && (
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
                          aria-label={disconnectLabel.replace('Disconnect', `Disconnect ${called}`)}
                          disabled={disconnectOff}
                          onClick={() => onDisconnect(connection)}
                        >
                          {disconnectLabel}
                        </Button>
                      )}
                    </div>
                  </li>
                )
              })}
            </ul>
          ) : (
            <p>This {source.noun} uses no other resource.</p>
          )}
          <p className="field__hint">
            Inside the cluster, the {source.noun} can reach only the resources in this list.
            “Connected” means that the cluster opened the way and delivered the secrets; vPole does
            not check whether the application uses them.
          </p>
        </section>
      )}
      {formItem && (
        <div hidden={!item || Boolean(otherForm)}>
          {locked ? (
            <EmptyState title={locked}>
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
            <FormSlot
              key={`${formItem}:${round}`}
              form={form}
              opened={openedConnection}
              active={active && Boolean(item)}
              onStateChange={reportState}
              onDone={(message) => {
                closeForm()
                // Opening a page clears the last message.
                notifications.publish(message)
              }}
              onCancel={closeForm}
              listHref={list}
            />
          )}
        </div>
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

/** Says before a removal which variables a restore would otherwise make work again. */
export function LostToARestore({ suspended }: { suspended: readonly BoundVariable[] }) {
  if (!suspended.length) return null
  const one = suspended.length === 1
  return (
    <Notice tone="warning">
      {suspended.map(({ name }) => name).join(', ')} {one ? 'uses' : 'use'} a suspended connection.
      A restore of its resource opens the connection again, but does not bring{' '}
      {one ? 'this variable' : 'these variables'} back.
    </Notice>
  )
}

/** Variables whose connection is not in the list. */
export function UnavailableVariables({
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
