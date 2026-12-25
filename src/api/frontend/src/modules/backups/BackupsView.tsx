// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useRef, useState } from 'react'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { canConfirmBackup, backupConfirmationText } from './confirmations'
import type { BackupConfirmation } from './confirmations'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useApiScope } from '../../data/useApiScope'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { secretPermissions } from '../secrets/permissions'
import { backupPermissions } from './permissions'
import {
  Button,
  DataTable,
  Field,
  Notice,
  ConfirmationDialog,
  RequiredFieldsNote,
} from '../../ui/components'
import { listState, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { backupApi, fetchBackupCredentialChoices, fetchBackupClusterChoices } from './api'
import {
  backupPolicyConfiguration,
  isBackupPolicyDirty,
  reapplyBackupPolicyChanges,
} from './configurationModel'
import { RestoreProfileField } from './RestoreProfileField'
import { useRestoreProfiles } from './useRestoreProfiles'
import type { BackupConfigurationVersion } from './configurationModel'
import type {
  BackupArchive,
  BackupDestinationInput,
  BackupPolicy,
  BackupPolicyInput,
  BackupRestoreInput,
  BackupRestoreSelection,
} from './types'

const writeInAnyGroup = { permission: backupPermissions.write, context: inAnyGroup }
const destinationList = {
  one: 'destination',
  many: 'destinations',
  purpose: 'A destination is the S3 storage that keeps the copies.',
  read: backupPermissions.read,
  create: { label: 'Connect storage', verb: 'connect', ...writeInAnyGroup },
} satisfies ListKind
const policyList = {
  one: 'policy',
  many: 'policies',
  purpose: 'A policy copies databases on a schedule to a place that you choose.',
  read: backupPermissions.read,
  create: { label: 'New policy', ...writeInAnyGroup },
} satisfies ListKind
const operationList: ListKind = {
  one: 'operation',
  many: 'operations',
  purpose: 'Backups and restores appear here when they start.',
  read: backupPermissions.read,
}

const originalProfiles = { computeProfileId: '', storageProfileId: '' }

type BackupEditor = { kind: 'destination' } | { kind: 'policy'; policyId: string | null } | null

const actionPermissions = {
  write: backupPermissions.write,
  delete: backupPermissions.delete,
  restore: backupPermissions.restore,
  forget: backupPermissions.archivesForget,
}

type BackupAction = keyof typeof actionPermissions

/** Whether an action is offered in a row's resource group, or in at least one group without one. */
type BackupAccess = (action: BackupAction, resourceGroupId?: string) => boolean

export function BackupsView() {
  const { api, tenant } = useAppServices()
  const can: BackupAccess = (action, resourceGroupId) =>
    tenant.can(actionPermissions[action], resourceGroupId ? { resourceGroupId } : inAnyGroup)
  const offered = Object.fromEntries(
    Object.keys(actionPermissions).map((action) => [action, can(action as BackupAction)]),
  )
  // Gaining an action's first group or losing its last starts a new workspace, so no editor or
  // confirmation outlives it. Row actions check their group on every render, and a confirmation
  // re-checks before running.
  return (
    <BackupWorkspace key={`${api.baseUrl}:${api.tenantId}:${JSON.stringify(offered)}`} can={can} />
  )
}

function BackupWorkspace({ can }: { can: BackupAccess }) {
  const { api, notifications, navigation } = useAppServices()
  const origin = useApiScope(api)
  const client = backupApi(api.baseUrl, origin.credential, api.tenantId)
  const scope = [api.baseUrl, api.tenantId]
  const destinations = useScopedQuery({
    scope,
    key: ['backups', 'destinations'],
    load: client.destinations,
  })
  const policies = useScopedQuery({ scope, key: ['backups', 'policies'], load: client.policies })
  const archives = useScopedQuery({ scope, key: ['backups', 'archives'], load: client.archives })
  const [historyCursors, setHistoryCursors] = useState<string[]>([])
  const historyCursor = historyCursors.at(-1)
  const operations = useScopedQuery({
    scope,
    key: ['backups', 'operations', historyCursor],
    interval: 10000,
    load: (signal) => client.operations(signal, historyCursor),
  })
  const [archiveId, setArchiveId] = useState('')
  const archive = archives.resource?.find((item) => item.id === archiveId)
  const catalog = useScopedQuery({
    scope,
    key: ['backups', 'catalog', archiveId],
    enabled: Boolean(archive),
    load: (signal) => client.catalog(archiveId, signal),
  })
  const mutation = useScopedMutation(origin.identity)
  const manualKeys = useRef(new Map<string, string>())
  const [confirmation, setConfirmation] = useState<BackupConfirmation | null>(null)
  const restoreKeys = useRef(new Map<string, string>())
  const [newName, setNewName] = useState('')
  const [targetTime, setTargetTime] = useState('')
  const [restoreStorage, setRestoreStorage] = useState('')
  const [profileSelection, setProfileSelection] = useState(originalProfiles)
  const restorable = archive && can('restore', archive.resourceGroupId) ? archive : undefined
  const profiles = useRestoreProfiles(restorable, profileSelection)
  const restoreReady = Boolean(newName.trim()) && profiles.compute.ready && profiles.storage.ready
  const [editor, setEditor] = useState<BackupEditor>(null)
  const [pendingEditor, setPendingEditor] = useState<{ next: BackupEditor } | null>(null)
  const dirtyEditor = useRef(false)
  const editorDirty = useCallback((dirty: boolean) => {
    dirtyEditor.current = dirty
  }, [])
  const editingPolicy =
    editor?.kind === 'policy' && editor.policyId
      ? policies.resource?.find((item) => item.id === editor.policyId)
      : undefined
  const changeEditor = (next: BackupEditor) => {
    dirtyEditor.current = false
    setEditor(next)
    setPendingEditor(null)
  }
  const requestEditor = (next: BackupEditor) => {
    if (mutation.busy) return
    if (dirtyEditor.current) setPendingEditor({ next })
    else changeEditor(next)
  }
  const refresh = async () => {
    await Promise.all([
      destinations.refreshAfterWrite(),
      policies.refreshAfterWrite(),
      archives.refreshAfterWrite(),
      operations.refreshAfterWrite(),
    ])
  }
  const run = (action: (signal: AbortSignal) => Promise<unknown>, done?: () => void) => {
    void mutation
      .run(action, async () => {
        if (!origin.isCurrent()) return
        done?.()
        setHistoryCursors([])
        notifications.publish('Request accepted.')
        await refresh()
      })
      .catch(() => {})
  }
  const restore = (source: BackupArchive, selection: BackupRestoreSelection) => {
    if (!restoreReady) return
    const body: BackupRestoreInput = {
      ...selection,
      name: newName.trim(),
      confirmed: true,
      idempotencyKey: crypto.randomUUID(),
      ...(restoreStorage && { storageGiB: Number(restoreStorage) }),
      ...(profiles.compute.requestedId && { computeProfileId: profiles.compute.requestedId }),
      ...(profiles.storage.requestedId && { storageProfileId: profiles.storage.requestedId }),
    }
    const key = JSON.stringify([
      source.id,
      body.name,
      body.backupId,
      body.targetTime,
      body.storageGiB,
      body.computeProfileId,
      body.storageProfileId,
    ])
    body.idempotencyKey = restoreKeys.current.get(key) ?? body.idempotencyKey
    restoreKeys.current.set(key, body.idempotencyKey)
    const names = { compute: profiles.compute.selected, storage: profiles.storage.selected }
    if (body.backupId !== undefined) {
      const copy = catalog.resource?.find((item) => item.backupId === body.backupId)
      if (copy)
        setConfirmation({
          kind: 'restoreCopy',
          archive: source,
          command: body,
          copy,
          profiles: names,
        })
    } else setConfirmation({ kind: 'restoreTime', archive: source, command: body, profiles: names })
  }
  const confirmationAllowed =
    confirmation &&
    origin.isCurrent() &&
    canConfirmBackup(confirmation, {
      canDelete: can('delete', confirmationGroup(confirmation)),
      canRestore: can('restore', confirmationGroup(confirmation)),
      canForget: can('forget', confirmationGroup(confirmation)),
      archiveId,
      destinations: hasHealthyCurrentQueryData(destinations) ? destinations.resource : null,
      policies: hasHealthyCurrentQueryData(policies) ? policies.resource : null,
      archives: hasHealthyCurrentQueryData(archives) ? archives.resource : null,
      catalog: hasHealthyCurrentQueryData(catalog) ? catalog.resource : null,
    })
  const confirm = () => {
    if (!confirmation || !confirmationAllowed || mutation.busy) return
    const selected = confirmation
    run(
      (signal) => {
        switch (selected.kind) {
          case 'disconnect':
            return client.deleteDestination(selected.destination, signal)
          case 'deletePolicy':
            return client.deletePolicy(selected.policy, signal)
          case 'forgetArchive':
            return client.forgetArchive(selected.archive.id, signal)
          case 'restoreCopy':
          case 'restoreTime':
            return client.restore(selected.archive.id, selected.command, signal)
        }
      },
      () => {
        if (selected.kind === 'restoreCopy' || selected.kind === 'restoreTime') {
          for (const [key, value] of restoreKeys.current)
            if (value === selected.command.idempotencyKey) restoreKeys.current.delete(key)
        }
        setConfirmation(null)
      },
    )
  }
  const toggleDestination = () =>
    requestEditor(editor?.kind === 'destination' ? null : { kind: 'destination' })
  const togglePolicy = () =>
    requestEditor(
      editor?.kind === 'policy' && editor.policyId === null
        ? null
        : { kind: 'policy', policyId: null },
    )
  const destinationsState = listState(destinations, destinations.resource?.length ?? 0)
  const policiesState = listState(policies, policies.resource?.length ?? 0)
  const operationsState = listState(operations, operations.resource?.items.length ?? 0, {
    laterPage: historyCursors.length > 0,
  })
  const confirmationText = confirmation ? backupConfirmationText(confirmation) : null

  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <h1>Backups</h1>
        </div>
        <Button onClick={() => void refresh()}>Refresh</Button>
      </header>
      {archives.error && <Notice tone="error">{archives.error}</Notice>}
      {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
      <h2>Destinations</h2>
      {showsListTools(destinationsState, destinations) && can('write') && (
        <Button onClick={toggleDestination}>{destinationList.create.label}</Button>
      )}
      {editor?.kind === 'destination' && (
        <DestinationForm
          can={can}
          busy={mutation.busy}
          onDirtyChange={editorDirty}
          onSave={(input) =>
            run(
              (signal) => client.saveDestination(input, signal),
              () => changeEditor(null),
            )
          }
        />
      )}
      <ResourceList
        kind={destinationList}
        state={destinationsState}
        read={destinations}
        items={destinations.resource ?? []}
        create={{ onClick: toggleDestination }}
        plain
        table={{
          label: 'Backup destinations',
          rowTestId: (item) => `backup-destination-${item.id}`,
          itemKey: (item) => item.id,
          columns: [
            { id: 'name', label: 'Name', render: (item) => item.name },
            {
              id: 'location',
              label: 'Location',
              render: (item) => `${item.endpoint} · ${item.bucket}/${item.prefix}`,
            },
            {
              id: 'actions',
              label: 'Actions',
              render: (item) =>
                can('delete', item.resourceGroupId) && (
                  <div className="row-actions">
                    <Button
                      disabled={
                        mutation.busy ||
                        !hasHealthyCurrentQueryData(destinations) ||
                        Boolean(item.gitOps)
                      }
                      onClick={() =>
                        setConfirmation({
                          kind: 'disconnect',
                          destination: item,
                        })
                      }
                    >
                      Disconnect
                    </Button>
                  </div>
                ),
            },
          ],
        }}
      />
      <h2>Policies</h2>
      {showsListTools(policiesState, policies) && can('write') && (
        <Button onClick={togglePolicy}>{policyList.create.label}</Button>
      )}
      {editor?.kind === 'policy' && (
        <PolicyForm
          can={can}
          key={editor.policyId ?? 'new'}
          current={editingPolicy}
          busy={mutation.busy}
          onDirtyChange={editorDirty}
          destinations={(destinations.resource ?? [])
            .filter(
              (item) =>
                item.id === editingPolicy?.destinationId || can('write', item.resourceGroupId),
            )
            .map((item) => ({ id: item.id, name: item.name }))}
          onSave={(input, baseline) =>
            run(
              (signal) => client.savePolicy(input, signal, baseline),
              () => changeEditor(null),
            )
          }
        />
      )}
      <ResourceList
        kind={policyList}
        state={policiesState}
        read={policies}
        items={policies.resource ?? []}
        // A policy needs a place to copy to; the button for it is in the list above.
        create={destinationsState === 'nothing' ? undefined : { onClick: togglePolicy }}
        hint={destinationsState === 'nothing' ? 'Connect a destination first.' : undefined}
        table={{
          label: 'Backup policies',
          rowTestId: (item) => `backup-policy-${item.id}`,
          itemKey: (item) => item.id,
          columns: [
            { id: 'name', label: 'Policy', render: (item) => item.name },
            {
              id: 'schedule',
              label: 'Schedule (UTC)',
              render: (item) =>
                `${item.schedule}${item.deleting ? ' · Stopping' : item.suspended ? ' · Paused' : ''}`,
            },
            {
              id: 'next',
              label: 'Next backup',
              render: (item) =>
                item.nextScheduledAt
                  ? `${new Date(item.nextScheduledAt).toISOString()} · ${new Date(item.nextScheduledAt).toLocaleString()}`
                  : '—',
            },
            {
              id: 'last-base',
              label: 'Last successful base backup',
              render: (item) =>
                item.lastSuccessfulBackupAt
                  ? new Date(item.lastSuccessfulBackupAt).toLocaleString()
                  : '—',
            },
            {
              id: 'health',
              label: 'Health',
              render: (item) => item.failureCode ?? item.walArchivingStatus ?? '—',
            },
            {
              id: 'actions',
              label: 'Actions',
              render: (item) =>
                (can('write', item.resourceGroupId) || can('delete', item.resourceGroupId)) && (
                  <div className="row-actions">
                    {can('write', item.resourceGroupId) && (
                      <>
                        <Button
                          disabled={
                            mutation.busy ||
                            !hasHealthyCurrentQueryData(policies) ||
                            Boolean(item.deleting) ||
                            Boolean(item.gitOps)
                          }
                          onClick={() => {
                            if (editor?.kind !== 'policy' || editor.policyId !== item.id)
                              requestEditor({ kind: 'policy', policyId: item.id })
                          }}
                        >
                          Edit
                        </Button>
                        <Button
                          disabled={
                            mutation.busy ||
                            !hasHealthyCurrentQueryData(policies) ||
                            Boolean(item.deleting)
                          }
                          onClick={() => {
                            const id = manualKeys.current.get(item.id) ?? crypto.randomUUID()
                            manualKeys.current.set(item.id, id)
                            run(
                              (signal) => client.run(item.id, id, signal),
                              () => {
                                manualKeys.current.delete(item.id)
                              },
                            )
                          }}
                        >
                          Back up now
                        </Button>
                        <Button
                          disabled={
                            mutation.busy ||
                            !hasHealthyCurrentQueryData(policies) ||
                            Boolean(item.deleting) ||
                            Boolean(item.gitOps)
                          }
                          onClick={() =>
                            run((signal) =>
                              client.savePolicy(
                                { ...item, suspended: !item.suspended },
                                signal,
                                item,
                              ),
                            )
                          }
                        >
                          {item.suspended ? 'Resume scheduled backups' : 'Pause scheduled backups'}
                        </Button>
                      </>
                    )}
                    {can('delete', item.resourceGroupId) && (
                      <Button
                        disabled={
                          mutation.busy ||
                          !hasHealthyCurrentQueryData(policies) ||
                          Boolean(item.deleting) ||
                          Boolean(item.gitOps)
                        }
                        onClick={() =>
                          setConfirmation({
                            kind: 'deletePolicy',
                            policy: item,
                          })
                        }
                      >
                        Delete
                      </Button>
                    )}
                  </div>
                ),
            },
          ],
        }}
      />
      <h2>Available backups</h2>
      <Field label="Source archive">
        <select
          className="field__control"
          value={archiveId}
          onChange={(event) => {
            setArchiveId(event.target.value)
            setNewName('')
            setTargetTime('')
            setRestoreStorage('')
            setProfileSelection(originalProfiles)
            setConfirmation(null)
          }}
        >
          <option value="">Select an archive</option>
          {archives.resource?.map((item) => (
            <option key={item.id} value={item.id}>
              {item.resourceName} · {item.serverName}
              {item.active ? '' : ' · Retained'}
            </option>
          ))}
        </select>
      </Field>
      {archive && (
        <>
          {can('forget', archive.resourceGroupId) && !archive.active && (
            <Button
              disabled={mutation.busy}
              onClick={() =>
                setConfirmation({
                  kind: 'forgetArchive',
                  archive,
                })
              }
            >
              Forget retired archive
            </Button>
          )}
          <Button onClick={() => void catalog.refresh()}>Refresh backup list</Button>
          {catalog.error && <Notice tone="error">{catalog.error}</Notice>}
          {catalog.status === 'loading' && <p>Loading backups…</p>}
          {catalog.status === 'success' && catalog.resource?.length === 0 && (
            <p>No completed backups in this archive.</p>
          )}
          {restorable && <RequiredFieldsNote />}
          {can('restore', archive.resourceGroupId) && (
            <Field label="New cluster name">
              <input
                className="field__control"
                value={newName}
                onChange={(event) => setNewName(event.target.value)}
                required
              />
            </Field>
          )}
          {can('restore', archive.resourceGroupId) && (
            <Field label="Storage per instance (GiB, optional)">
              <input
                className="field__control"
                type="number"
                min={archive.storageGiB}
                step="1"
                value={restoreStorage}
                onChange={(event) => setRestoreStorage(event.target.value)}
              />
            </Field>
          )}
          {restorable && (
            <>
              <RestoreProfileField
                label="Compute profile"
                choice={profiles.compute}
                disabled={mutation.busy}
                onSelect={(computeProfileId) =>
                  setProfileSelection({ ...profileSelection, computeProfileId })
                }
              />
              <RestoreProfileField
                label="Storage profile"
                choice={profiles.storage}
                disabled={mutation.busy}
                onSelect={(storageProfileId) =>
                  setProfileSelection({ ...profileSelection, storageProfileId })
                }
              />
            </>
          )}
          <DataTable
            label="Completed backups"
            rowTestId={(item) => `backup-copy-${item.backupId}`}
            items={catalog.resource ?? []}
            itemKey={(item) => item.backupId}
            columns={[
              { id: 'id', label: 'Backup', render: (item) => item.backupId },
              {
                id: 'completed',
                label: 'Completed',
                render: (item) => new Date(item.completedAt).toLocaleString(),
              },
              {
                id: 'restore',
                label: 'Actions',
                render: (item) =>
                  can('restore', archive.resourceGroupId) && (
                    <Button
                      disabled={
                        mutation.busy ||
                        !restoreReady ||
                        !hasHealthyCurrentQueryData(catalog) ||
                        Boolean(catalog.error)
                      }
                      onClick={() => restore(archive, { backupId: item.backupId })}
                    >
                      Restore
                    </Button>
                  ),
              },
            ]}
          />
          {can('restore', archive.resourceGroupId) && archive.supportsPointInTimeRecovery && (
            <form
              onSubmit={(event) => {
                event.preventDefault()
                if (targetTime) restore(archive, { targetTime: new Date(targetTime).toISOString() })
              }}
            >
              <Field label="Recovery time (local)">
                <input
                  className="field__control"
                  type="datetime-local"
                  step="1"
                  required
                  value={targetTime}
                  onChange={(event) => setTargetTime(event.target.value)}
                />
              </Field>
              <Button
                type="submit"
                disabled={
                  mutation.busy ||
                  !restoreReady ||
                  !targetTime ||
                  !hasHealthyCurrentQueryData(catalog) ||
                  Boolean(catalog.error)
                }
              >
                Restore to chosen time
              </Button>
            </form>
          )}
        </>
      )}
      <h2>Operations</h2>
      <ResourceList
        kind={operationList}
        state={operationsState}
        read={operations}
        items={operations.resource?.items ?? []}
        onFirstPage={() => setHistoryCursors([])}
        plain
        table={{
          label: 'Backup and restore operations',
          rowTestId: (item) => `backup-operation-${item.id}`,
          itemKey: (item) => item.id,
          columns: [
            { id: 'kind', label: 'Operation', render: (item) => item.kind },
            { id: 'state', label: 'State', render: (item) => item.failureCode ?? item.state },
            {
              id: 'time',
              label: 'Started',
              render: (item) => new Date(item.createdAt).toLocaleString(),
            },
            {
              id: 'resource',
              label: 'Restored resource',
              render: (item) => {
                const source = archives.resource?.find((entry) => entry.id === item.archiveId)
                return item.state === 'Succeeded' && item.newResourceId && source ? (
                  <a
                    href={navigation.resourceHref({
                      resourceTypeId: source.resourceType,
                      resourceId: item.newResourceId,
                    })}
                  >
                    Open resource
                  </a>
                ) : null
              },
            },
          ],
        }}
      />
      {(operationsState === 'rows' || historyCursors.length > 0) && (
        <div className="row-actions">
          <Button
            disabled={historyCursors.length === 0}
            onClick={() => setHistoryCursors((current) => current.slice(0, -1))}
          >
            Newer operations
          </Button>
          <Button
            disabled={!hasHealthyCurrentQueryData(operations) || !operations.resource.nextCursor}
            onClick={() => {
              const next = operations.resource?.nextCursor
              if (next) setHistoryCursors((current) => [...current, next])
            }}
          >
            Older operations
          </Button>
        </div>
      )}
      {pendingEditor && (
        <ConfirmationDialog
          title="Discard unsaved changes?"
          confirmLabel="Discard changes"
          onCancel={() => setPendingEditor(null)}
          onConfirm={() => changeEditor(pendingEditor.next)}
        >
          The current form has unsaved changes.
        </ConfirmationDialog>
      )}
      {confirmation && confirmationText && (
        <ConfirmationDialog
          title={confirmationText.title}
          confirmLabel="Confirm"
          busy={mutation.busy}
          onCancel={() => setConfirmation(null)}
          confirmDisabled={!confirmationAllowed}
          onConfirm={confirm}
        >
          {confirmationText.description}
          {!confirmationAllowed && (
            <Notice tone="error">
              The selected data changed or could not be refreshed. Cancel and review the current
              selection.
            </Notice>
          )}
        </ConfirmationDialog>
      )}
    </section>
  )
}

/** The group whose permission a confirmation needs: its destination's, policy's or archive's. */
function confirmationGroup(confirmation: BackupConfirmation) {
  switch (confirmation.kind) {
    case 'disconnect':
      return confirmation.destination.resourceGroupId
    case 'deletePolicy':
      return confirmation.policy.resourceGroupId
    case 'forgetArchive':
    case 'restoreCopy':
    case 'restoreTime':
      return confirmation.archive.resourceGroupId
  }
}

function DestinationForm({
  busy,
  onDirtyChange,
  onSave,
  can,
}: {
  can: BackupAccess
  busy: boolean
  onSave: (input: BackupDestinationInput) => void
  onDirtyChange: (dirty: boolean) => void
}) {
  const [input, setInput] = useState<BackupDestinationInput>({
    name: '',
    resourceGroupId: '',
    isolationScopeId: '',
    endpoint: '',
    bucket: '',
    prefix: '',
    credentialSecretId: '',
    accessKeyIdKey: 'ACCESS_KEY_ID',
    secretAccessKeyKey: 'ACCESS_SECRET_KEY',
  })
  const [baseline] = useState(input)
  const dirty = JSON.stringify(input) !== JSON.stringify(baseline)
  useUnsavedChanges(dirty, 'Backup destination')
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const { api, tenant } = useAppServices()
  const origin = useApiScope(api)
  const credentials = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['backups', 'credential-choices'],
    load: (signal) =>
      fetchBackupCredentialChoices(api.baseUrl, origin.credential, api.tenantId, signal),
  })
  const labels: Partial<Record<keyof BackupDestinationInput, string>> = {
    name: 'Name',
    endpoint: 'S3 endpoint',
    bucket: 'Bucket',
    prefix: 'Prefix',
    accessKeyIdKey: 'Access key name in Secret',
    secretAccessKeyKey: 'Secret key name in Secret',
  }
  return (
    <form
      onSubmit={(event) => {
        event.preventDefault()
        onSave(input)
      }}
    >
      <RequiredFieldsNote />
      <fieldset disabled={busy} className="form-grid">
        {credentials.error && <Notice tone="error">{credentials.error}</Notice>}
        <Field label="Storage credentials">
          <select
            className="field__control"
            required
            value={input.credentialSecretId}
            onChange={(event) => {
              const secret = credentials.resource?.find((item) => item.id === event.target.value)
              setInput({
                ...input,
                credentialSecretId: secret?.id ?? '',
                resourceGroupId: secret?.resourceGroupId ?? '',
                isolationScopeId: secret?.isolationScopeId ?? '',
              })
            }}
          >
            <option value="">Select a Secret</option>
            {credentials.resource
              ?.filter(
                (item) =>
                  !item.managedBy &&
                  can('write', item.resourceGroupId) &&
                  // Pole binds the Secret to the destination, which changes the Secret.
                  tenant.can(secretPermissions.write, { resourceGroupId: item.resourceGroupId }),
              )
              .map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                </option>
              ))}
          </select>
        </Field>
        {(Object.keys(labels) as (keyof BackupDestinationInput)[]).map((key) => (
          <Field label={labels[key]!} key={key}>
            <input
              className="field__control"
              type={key === 'endpoint' ? 'url' : 'text'}
              value={input[key]}
              required={key !== 'prefix'}
              onChange={(event) => setInput({ ...input, [key]: event.target.value })}
            />
          </Field>
        ))}
        <Button type="submit">Connect destination</Button>
      </fieldset>
    </form>
  )
}

function PolicyForm({
  current,
  busy,
  onDirtyChange,
  destinations,
  onSave,
  can,
}: {
  can: BackupAccess
  busy: boolean
  destinations: { id: string; name: string }[]
  onSave: (input: BackupPolicyInput, baseline?: BackupConfigurationVersion) => void
  current?: BackupPolicy
  onDirtyChange: (dirty: boolean) => void
}) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const clusters = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['backups', 'cluster-choices'],
    load: (signal) =>
      fetchBackupClusterChoices(api.baseUrl, origin.credential, api.tenantId, signal),
  })
  const [state, setState] = useState(() => backupPolicyConfiguration(current))
  const input = state.draft
  const setInput = (draft: BackupPolicyInput) => setState({ ...state, draft })
  const policyUnavailable = Boolean(state.version && !current)
  const changedOnServer = Boolean(
    current && state.version && current.revision !== state.version.revision,
  )
  const dirty = isBackupPolicyDirty(state)
  useUnsavedChanges(dirty, 'Backup policy')
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  return (
    <form
      onSubmit={(event) => {
        event.preventDefault()
        if (!changedOnServer && !policyUnavailable) onSave(input, state.version)
      }}
    >
      <RequiredFieldsNote />
      {policyUnavailable && (
        <Notice tone="error">
          This policy is no longer available. The draft has been kept for review.
        </Notice>
      )}
      {changedOnServer && current && (
        <Notice tone="info">
          This policy changed on the server. Latest schedule: {current.schedule}; recovery window:{' '}
          {current.retentionDays} days.
          <Button
            disabled={busy}
            onClick={() => setState(reapplyBackupPolicyChanges(state, current))}
          >
            Reapply my changes
          </Button>
          <Button disabled={busy} onClick={() => setState(backupPolicyConfiguration(current))}>
            Discard my changes
          </Button>
        </Notice>
      )}
      <fieldset disabled={busy} className="form-grid">
        <Field label="Policy name">
          <input
            className="field__control"
            required
            disabled={Boolean(current)}
            value={input.name}
            onChange={(event) => setInput({ ...input, name: event.target.value })}
          />
        </Field>
        {clusters.error && <Notice tone="error">{clusters.error}</Notice>}
        <Field label="PostgreSQL cluster">
          <select
            className="field__control"
            required
            disabled={Boolean(current)}
            value={input.resourceId}
            onChange={(event) => setInput({ ...input, resourceId: event.target.value })}
          >
            <option value="">Select a cluster</option>
            {clusters.resource
              ?.filter(
                (item) =>
                  item.id === current?.resourceId ||
                  (item.lifecycle === 'Active' && can('write', item.resourceGroupId)),
              )
              .map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                </option>
              ))}
          </select>
        </Field>
        <Field label="Destination">
          <select
            className="field__control"
            required
            value={input.destinationId}
            onChange={(event) => setInput({ ...input, destinationId: event.target.value })}
          >
            <option value="">Select destination</option>
            {destinations.map((item) => (
              <option key={item.id} value={item.id}>
                {item.name}
              </option>
            ))}
          </select>
        </Field>
        <Field label="Schedule (UTC)">
          <input
            className="field__control"
            required
            value={input.schedule}
            onChange={(event) => setInput({ ...input, schedule: event.target.value })}
          />
        </Field>
        <Field label="Recovery window (days)" hint="How far back you can restore the cluster.">
          <input
            className="field__control"
            type="number"
            min="1"
            required
            value={input.retentionDays}
            onChange={(event) => setInput({ ...input, retentionDays: Number(event.target.value) })}
          />
        </Field>
        <Button type="submit" disabled={changedOnServer || policyUnavailable}>
          {current ? 'Save policy' : 'Create policy'}
        </Button>
      </fieldset>
    </form>
  )
}
