// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useState } from 'react'
import { validationMessage } from '../../api/transport'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import {
  Button,
  ConfirmationDialog,
  DataTable,
  EmptyState,
  Field,
  Notice,
  RequiredFieldsNote,
  StatusBadge,
  type TableColumn,
} from '../../ui/components'
import { createIsolationScope, deleteIsolationScope, retryRuntimeCell } from './api'
import { resourceGroupPermissions } from './permissions'
import { shortTime } from './shortTime'
import type { IsolationScope, RuntimeCell } from './types'
import { useGroupWrites } from './useGroupWrites'
import { useRuntimeCells, type IsolationScopes } from './useIsolation'

const cellFailures: Record<string, string> = {
  NamespaceOwnershipConflict: 'A namespace with this name belongs to somebody else.',
  NamespaceOperationFailed: 'The cluster did not accept the namespace.',
  NetworkPolicyOwnershipConflict: 'A network policy with this name belongs to somebody else.',
  NetworkPolicyApplyFailed: 'The network of the namespace could not be closed.',
}

export function GroupIsolation({
  groupId,
  scopes,
  onDirtyChange,
}: {
  groupId: string
  scopes: IsolationScopes
  onDirtyChange: (dirty: boolean) => void
}) {
  const { api, tenant } = useAppServices()
  const inGroup = { resourceGroupId: groupId }
  const canWrite = tenant.can(resourceGroupPermissions.write, inGroup)
  const canDelete = tenant.can(resourceGroupPermissions.deleteIsolationScope, inGroup)
  const cells = useRuntimeCells(groupId, scopes)
  const retry = useGroupWrites(groupId)
  /** Null until the form was open; its button then gets the focus back. */
  const [creating, setCreating] = useState<boolean | null>(null)
  const [deleting, setDeleting] = useState<IsolationScope | null>(null)
  const items = scopes.resource ?? []
  const deletable = (scope: IsolationScope) =>
    !scope.isDefault &&
    scope.lifecycle === 'active' &&
    canEditDesiredConfiguration(canDelete, scope.gitOps)
  /** A scope usually has one namespace, but it can have more; one that is not ready must not be hidden. */
  const cellsOf = (scope: IsolationScope) =>
    (cells.resource ?? []).filter(
      (cell) => cell.isolationScopeId === scope.id && cell.state !== 'deleted',
    )
  const failed = items.flatMap((scope) =>
    cellsOf(scope).flatMap((cell) => (cell.state === 'failed' ? [{ scope, cell }] : [])),
  )
  return (
    <>
      <section className="panel group-isolation">
        <div className="panel__header">
          <h2 className="panel__title">Isolation scopes</h2>
          {canWrite && !creating && (
            <Button autoFocus={creating === false} onClick={() => setCreating(true)}>
              New isolation scope
            </Button>
          )}
        </div>
        <p>
          Each scope is a separate Kubernetes namespace with a closed network. Resources reach each
          other only through a connection, also inside one scope. A new resource goes to the default
          scope unless you choose another one. Most groups need only that one; add a scope to keep a
          part apart, such as a test copy.
        </p>
        {creating && canWrite && (
          <NewScope
            groupId={groupId}
            onDirtyChange={onDirtyChange}
            onClose={() => setCreating(false)}
          />
        )}
        {failed.map(({ scope, cell }) => (
          <Notice key={cell.id} tone="error">
            The namespace{' '}
            {cellsOf(scope).length > 1 && (
              <>
                <code>{cell.kubernetesNamespace}</code>{' '}
              </>
            )}
            of “{scope.name}” is not ready, so nothing new can run in it.{' '}
            {cellFailures[cell.failureCode ?? ''] ?? cell.failureCode}
            {cell.retryNotBeforeUtc &&
              ` vPole tries again at ${shortTime(cell.retryNotBeforeUtc)}.`}{' '}
            {canWrite && (
              <Button
                disabled={retry.busy}
                onClick={() =>
                  void retry
                    .run((token, signal) =>
                      retryRuntimeCell(api.baseUrl, groupId, cell.id, token, api.tenantId, signal),
                    )
                    .catch(() => {})
                }
              >
                Try again now
              </Button>
            )}
          </Notice>
        ))}
        {retry.error && <Notice tone="error">{retry.error}</Notice>}
        {scopes.failure && scopes.resource && (
          <Notice tone="error">
            {scopes.failure} The last loaded scopes are shown.{' '}
            <Button onClick={() => void scopes.refresh()}>Try again</Button>
          </Notice>
        )}
        {cells.failure && (
          <Notice tone="error">
            The state of the namespaces could not be loaded.{' '}
            <Button onClick={() => void cells.refresh()}>Try again</Button>
          </Notice>
        )}
        {scopes.resource ? (
          <DataTable
            label="Isolation scopes"
            items={items}
            itemKey={(scope) => scope.id}
            columns={(
              [
                {
                  id: 'name',
                  label: 'Scope',
                  render: (scope) => (
                    <>
                      <strong>{scope.name}</strong>
                      {scope.isDefault && <small>Used by default</small>}
                      {scope.gitOps && <small>Managed in Git</small>}
                    </>
                  ),
                },
                {
                  id: 'status',
                  label: 'Status',
                  render: (scope) => (
                    <ScopeStatus scope={scope} cells={cellsOf(scope)} read={cells} />
                  ),
                },
                {
                  id: 'namespace',
                  label: 'Kubernetes namespace',
                  render: (scope) =>
                    cellsOf(scope).length
                      ? cellsOf(scope).map((cell) => (
                          <div key={cell.id}>
                            <code>{cell.kubernetesNamespace}</code>
                          </div>
                        ))
                      : '—',
                },
                {
                  id: 'actions',
                  label: 'Actions',
                  render: (scope) =>
                    deletable(scope) && (
                      <Button
                        variant="danger"
                        aria-label={`Delete ${scope.name}`}
                        onClick={() => setDeleting(scope)}
                      >
                        Delete
                      </Button>
                    ),
                },
              ] satisfies TableColumn<IsolationScope>[]
            ).filter((column) => column.id !== 'actions' || canDelete)}
          />
        ) : (
          <EmptyState
            title={
              scopes.status === 'error'
                ? 'The isolation scopes could not be loaded.'
                : 'Loading isolation scopes…'
            }
            error={scopes.status === 'error'}
          >
            {scopes.status === 'error' && (
              <Button onClick={() => void scopes.refresh()}>Try again</Button>
            )}
          </EmptyState>
        )}
      </section>
      {deleting && (
        <DeleteScope
          groupId={groupId}
          scope={deleting}
          unchanged={items.some((scope) => scope.id === deleting.id && deletable(scope))}
          onClose={() => setDeleting(null)}
        />
      )}
    </>
  )
}

function ScopeStatus({
  scope,
  cells,
  read,
}: {
  scope: IsolationScope
  cells: readonly RuntimeCell[]
  read: { resource: unknown }
}) {
  const deleting = <StatusBadge tone="info">Deleting</StatusBadge>
  if (scope.lifecycle === 'deleting') return deleting
  if (!read.resource) return <StatusBadge>Not known</StatusBadge>
  // The namespace appears with the first resource of the scope.
  if (!cells.length) return <StatusBadge>Not used yet</StatusBadge>
  // With several namespaces the one that is furthest from ready decides.
  const has = (state: RuntimeCell['state']) => cells.some((cell) => cell.state === state)
  if (has('failed')) return <StatusBadge tone="danger">Not ready</StatusBadge>
  if (has('provisioning')) return <StatusBadge tone="info">Being prepared</StatusBadge>
  if (has('deleting')) return deleting
  return <StatusBadge tone="success">Ready</StatusBadge>
}

function NewScope({
  groupId,
  onDirtyChange,
  onClose,
}: {
  groupId: string
  onDirtyChange: (dirty: boolean) => void
  onClose: () => void
}) {
  const { api, notifications } = useAppServices()
  const writes = useGroupWrites(groupId)
  const [name, setName] = useState('')
  const dirty = Boolean(name)
  useUnsavedChanges(dirty, 'New isolation scope')
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const id = useId()
  const fieldError = validationMessage(writes.failure, 'name')
  return (
    <form
      className="group-new-scope"
      aria-label="New isolation scope"
      onSubmit={(event) => {
        event.preventDefault()
        void writes
          .run(
            (token, signal) =>
              createIsolationScope(api.baseUrl, groupId, name.trim(), token, api.tenantId, signal),
            (scope) => {
              onClose()
              notifications.publish(`Isolation scope ${scope.name} was created.`)
            },
          )
          .catch(() => {})
      }}
    >
      <RequiredFieldsNote />
      <Field
        label="Name"
        hint="Lowercase letters, digits and hyphens, starting with a letter. It cannot be changed later."
      >
        <input
          className="field__control"
          value={name}
          onChange={(event) => {
            setName(event.target.value)
            writes.clearError()
          }}
          required
          maxLength={63}
          autoFocus
          disabled={writes.busy}
          aria-invalid={Boolean(fieldError)}
          aria-describedby={fieldError ? `${id}-error` : undefined}
        />
        {fieldError && (
          <span id={`${id}-error`} className="field-error">
            {fieldError}
          </span>
        )}
      </Field>
      {writes.error && !fieldError && <Notice tone="error">{writes.error}</Notice>}
      <div className="row-actions">
        <Button variant="primary" type="submit" disabled={writes.busy}>
          {writes.busy ? 'Creating…' : 'Create isolation scope'}
        </Button>
        <Button disabled={writes.busy} onClick={onClose}>
          Cancel
        </Button>
      </div>
    </form>
  )
}

function DeleteScope({
  groupId,
  scope,
  unchanged,
  onClose,
}: {
  groupId: string
  scope: IsolationScope
  /** Whether the scope can still be deleted, as when the dialog opened. */
  unchanged: boolean
  onClose: () => void
}) {
  const { api, notifications } = useAppServices()
  const writes = useGroupWrites(groupId)
  return (
    <ConfirmationDialog
      title={`Delete ${scope.name}?`}
      confirmLabel="Delete isolation scope"
      busy={writes.busy}
      confirmDisabled={!unchanged}
      onCancel={onClose}
      onConfirm={() =>
        void writes
          .run(
            (token, signal) =>
              deleteIsolationScope(api.baseUrl, groupId, scope.id, token, api.tenantId, signal),
            () => {
              onClose()
              notifications.publish(`Isolation scope ${scope.name} is being deleted.`)
            },
          )
          .catch(() => {})
      }
    >
      <p>
        Its namespace is removed from the cluster. This works only when no resource uses the scope.
      </p>
      {writes.error && <Notice tone="error">{writes.error}</Notice>}
    </ConfirmationDialog>
  )
}
