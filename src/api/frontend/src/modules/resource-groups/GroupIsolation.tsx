// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useState } from 'react'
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

export function GroupIsolation({ groupId, scopes }: { groupId: string; scopes: IsolationScopes }) {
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
  const cellOf = (scope: IsolationScope) =>
    cells.resource?.find((cell) => cell.isolationScopeId === scope.id && cell.state !== 'deleted')
  const failed = items.flatMap((scope) => {
    const cell = cellOf(scope)
    return cell?.state === 'failed' ? [{ scope, cell }] : []
  })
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
        {creating && canWrite && <NewScope groupId={groupId} onClose={() => setCreating(false)} />}
        {failed.map(({ scope, cell }) => (
          <Notice key={scope.id} tone="error">
            The namespace of “{scope.name}” is not ready, so nothing new can run in it.{' '}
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
                    <ScopeStatus scope={scope} cell={cellOf(scope)} read={cells} />
                  ),
                },
                {
                  id: 'namespace',
                  label: 'Kubernetes namespace',
                  render: (scope) => {
                    const cell = cellOf(scope)
                    return cell ? <code>{cell.kubernetesNamespace}</code> : '—'
                  },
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
  cell,
  read,
}: {
  scope: IsolationScope
  cell?: RuntimeCell
  read: { resource: unknown }
}) {
  if (scope.lifecycle === 'deleting' || cell?.state === 'deleting')
    return <StatusBadge tone="info">Deleting</StatusBadge>
  if (!read.resource) return <StatusBadge>Not known</StatusBadge>
  // The namespace appears with the first resource of the scope.
  if (!cell) return <StatusBadge>Not used yet</StatusBadge>
  if (cell.state === 'ready') return <StatusBadge tone="success">Ready</StatusBadge>
  if (cell.state === 'failed') return <StatusBadge tone="danger">Not ready</StatusBadge>
  return <StatusBadge tone="info">Being prepared</StatusBadge>
}

function NewScope({ groupId, onClose }: { groupId: string; onClose: () => void }) {
  const { api, notifications } = useAppServices()
  const writes = useGroupWrites(groupId)
  const [name, setName] = useState('')
  useUnsavedChanges(Boolean(name), 'New isolation scope')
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
