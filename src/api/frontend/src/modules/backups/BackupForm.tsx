// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState, type ReactNode } from 'react'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import {
  backupPolicyConfiguration,
  isBackupPolicyDirty,
  reapplyBackupPolicyChanges,
  savedBackupPolicyConfiguration,
} from './configurationModel'
import { policyType } from './pages'
import { backupPermissions } from './permissions'
import type { ProtectedDatabase } from './protection'
import { describeSchedule } from './texts'
import type { BackupPolicyDraft } from './types'
import { useBackupWrites } from './useBackupWrites'
import { useDestinations, usePolicyWrites } from './useProtection'

const policySuffix = '-backups'

/** A name that the API accepts, made from the name of the database. */
const policyName = (database: string) => {
  const start = database
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+/, '')
    .slice(0, resourceNameMaximumLength - policySuffix.length)
    .replace(/-+$/, '')
  return `${start}${policySuffix}`.replace(/^-/, '')
}

/** Backups for a database that has none. */
export function NewBackupForm({
  candidates,
  initialDatabase,
}: {
  /** The databases to choose from; null while they are not known. */
  candidates: readonly ProtectedDatabase[] | null
  initialDatabase: string
}) {
  const { navigation } = useAppServices()
  const { create } = usePolicyWrites()
  const writes = useBackupWrites()
  const [chosen, setChosen] = useState(initialDatabase)
  const [input, setInput] = useState(() => backupPolicyConfiguration().draft)
  /** Null until the user writes a name of their own. */
  const [ownName, setOwnName] = useState<string | null>(null)
  const [moreOpen, setMoreOpen] = useState(false)
  const [saved, setSaved] = useState(false)
  const [initial] = useState(input)
  const database = candidates?.find((item) => item.id === chosen)
  const name = ownName ?? (database ? policyName(database.name) : '')
  const nameTaken = writes.errorCode === 'backups.policy-name-exists'
  const [shownErrorCode, setShownErrorCode] = useState('')
  if (writes.errorCode !== shownErrorCode) {
    setShownErrorCode(writes.errorCode)
    if (nameTaken) setMoreOpen(true)
  }
  useUnsavedChanges(
    !saved &&
      (chosen !== initialDatabase ||
        ownName !== null ||
        JSON.stringify(input) !== JSON.stringify(initial)),
    'Set up backups',
  )
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        if (writes.busy || !database) return
        // A closed panel has no field that the browser could point at.
        if (!isResourceName(name.trim())) return setMoreOpen(true)
        writes.run((signal) => create(name.trim(), database.name, input, signal), {
          message: `Backups of ${database.name} are set up.`,
          accepted: () => {
            setSaved(true)
            navigation.openResource(
              { resourceTypeId: policyType, resourceId: database.id },
              { replace: true },
            )
          },
        })
      }}
    >
      <BackupFields
        input={input}
        onChange={(changes) => setInput({ ...input, ...changes })}
        database={database}
        busy={writes.busy}
        databaseField={
          <Field
            label="Database"
            hint="Only databases without backups are listed."
            note={
              candidates?.length === 0 && (
                <span className="field-missing">
                  Every database that you can change has backups already.
                </span>
              )
            }
          >
            <select
              className="field__control"
              required
              value={database?.id ?? ''}
              onChange={(event) => {
                setChosen(event.target.value)
                setInput({ ...input, destinationId: '' })
                if (nameTaken) writes.clearError()
              }}
            >
              <option value="">{candidates ? 'Select a database' : 'Loading…'}</option>
              {candidates?.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                </option>
              ))}
            </select>
          </Field>
        }
      >
        <Disclosure title="More settings" open={moreOpen} onToggle={setMoreOpen}>
          <Field
            label="Policy name"
            hint={`The name of these backups for Git and the API. ${resourceNameRule} It cannot change later.`}
          >
            <input
              className="field__control"
              required
              maxLength={resourceNameMaximumLength}
              pattern={resourceNamePattern}
              value={name}
              aria-invalid={nameTaken}
              onChange={(event) => {
                setOwnName(event.target.value)
                if (nameTaken) writes.clearError()
              }}
            />
            {nameTaken && (
              <span className="field-error">Other backups have this name. Enter another one.</span>
            )}
          </Field>
        </Disclosure>
      </BackupFields>
      <BackupSummary input={input}>
        {writes.error && <Notice tone="error">{writes.error}</Notice>}
        <div className="create-layout__actions">
          <Button variant="primary" type="submit" disabled={writes.busy}>
            {writes.busy ? 'Setting up…' : 'Set up backups'}
          </Button>
          <a className="button" href={navigation.href('backups')}>
            Cancel
          </a>
        </div>
      </BackupSummary>
    </form>
  )
}

/** A change of the backups of one database. The draft stays when someone else changes or stops them. */
export function BackupChangeForm({
  database,
  locked,
  onDirtyChange,
}: {
  database: ProtectedDatabase
  /** The backups can no longer be changed here; only the draft is left to look at. */
  locked: boolean
  onDirtyChange: (dirty: boolean) => void
}) {
  const { change: changePolicy } = usePolicyWrites()
  const writes = useBackupWrites(database.resourceGroupId)
  const { policy } = database
  const [state, setState] = useState(() => backupPolicyConfiguration(policy))
  const { draft: input, version } = state
  const dirty = isBackupPolicyDirty(state)
  // A policy with another ID was set up after the one of this draft was stopped.
  const replaced = Boolean(policy && version && policy.id !== version.id)
  const newer = Boolean(policy && version && (replaced || policy.revision > version.revision))
  if (policy && newer && !dirty) setState(backupPolicyConfiguration(policy))
  useUnsavedChanges(dirty, `Backups of ${database.name}`)
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const conflict = newer && dirty
  const moved = Boolean(policy && policy.destinationId !== input.destinationId)
  const adopt = (next: typeof state) => {
    writes.clearError()
    setState(next)
  }
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        if (writes.busy || !version || !dirty || conflict || locked) return
        writes.run((signal) => changePolicy(version, input, signal), {
          message: `The backups of ${database.name} were changed.`,
          accepted: (saved) => setState(savedBackupPolicyConfiguration(state, saved)),
        })
      }}
    >
      <BackupFields
        input={input}
        onChange={(changes) => setState({ ...state, draft: { ...input, ...changes } })}
        database={database}
        busy={writes.busy}
        moved={moved}
      >
        {locked && (
          <Notice tone="error">
            {policy
              ? 'These backups can no longer be changed here. Your draft is kept for review.'
              : 'These backups were stopped. Your draft is kept for review.'}{' '}
            <Button onClick={() => adopt(backupPolicyConfiguration(policy))}>
              Discard my changes
            </Button>
          </Notice>
        )}
        {conflict && !locked && policy && (
          <Notice>
            <p>
              Someone changed these backups while you were editing. The saved configuration now:{' '}
              {describeSchedule(policy.schedule)}, kept for {policy.retentionDays} days.
            </p>
            <div className="row-actions">
              <Button
                disabled={writes.busy}
                onClick={() => adopt(reapplyBackupPolicyChanges(state, policy))}
              >
                Reapply my changes
              </Button>
              <Button
                disabled={writes.busy}
                onClick={() => adopt(backupPolicyConfiguration(policy))}
              >
                Discard my changes
              </Button>
            </div>
          </Notice>
        )}
      </BackupFields>
      <BackupSummary input={input}>
        {writes.error && <Notice tone="error">{writes.error}</Notice>}
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={writes.busy || !dirty || conflict || locked}
          >
            {writes.busy ? 'Saving…' : 'Save changes'}
          </Button>
        </div>
      </BackupSummary>
    </form>
  )
}

/** Where, when and for how long: the same fields for new backups and for a change. */
function BackupFields({
  input,
  onChange,
  database,
  busy,
  databaseField,
  moved = false,
  children,
}: {
  input: BackupPolicyDraft
  onChange: (changes: Partial<BackupPolicyDraft>) => void
  database?: ProtectedDatabase
  busy: boolean
  databaseField?: ReactNode
  /** The change sends new copies to another storage. */
  moved?: boolean
  children?: ReactNode
}) {
  const { tenant, navigation } = useAppServices()
  const destinations = useDestinations()
  const isolationScope = database?.cluster?.placement.isolationScopeId
  // The server accepts only a storage in the resource group and the isolation scope of the database.
  const storages = (destinations.resource ?? []).filter(
    (item) =>
      item.id === input.destinationId ||
      (item.resourceGroupId === database?.resourceGroupId &&
        (!isolationScope || item.isolationScopeId === isolationScope) &&
        tenant.can(backupPermissions.write, { resourceGroupId: item.resourceGroupId })),
  )
  const storage = storages.find((item) => item.id === input.destinationId)
  const placeholder = !database
    ? 'Select a database first'
    : destinations.resource || destinations.failure
      ? 'Select a storage'
      : 'Loading…'
  return (
    <fieldset className="create-layout__fields" disabled={busy}>
      {!databaseField && children}
      <section className="panel" aria-label="Storage">
        <h2 className="panel__title">{databaseField ? 'Database and storage' : 'Storage'}</h2>
        <RequiredFieldsNote />
        {destinations.failure && (
          <Notice tone="error">
            {destinations.failure}{' '}
            <Button onClick={() => void destinations.refresh()}>Try again</Button>
          </Notice>
        )}
        <div className="field-pair">
          {databaseField}
          <Field
            label="Storage"
            hint="Only storage in the resource group and isolation scope of the database can be used."
            note={
              database && destinations.resource && !storages.length ? (
                <span className="field-missing">
                  There is no storage for this database.{' '}
                  <a href={navigation.href('backup-storage', 'create')}>Connect storage</a>
                </span>
              ) : undefined
            }
          >
            <select
              className="field__control"
              required
              value={input.destinationId}
              onChange={(event) => onChange({ destinationId: event.target.value })}
            >
              <option value="">{placeholder}</option>
              {input.destinationId && !storage && (
                <option value={input.destinationId}>{input.destinationId}</option>
              )}
              {storages.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                </option>
              ))}
            </select>
          </Field>
        </div>
        {moved && (
          <Notice>
            <p>
              New copies go to {storage?.name ?? 'the new storage'}.{' '}
              {input.suspended
                ? 'The schedule is paused, so choose “Back up now” after the change to make the first one.'
                : 'The first one starts at the next planned time. Choose “Back up now” after the change to have it earlier.'}
            </p>
            <p>
              The copies that exist stay where they are and can still be restored. vPole no longer
              removes them when they get old.
            </p>
          </Notice>
        )}
      </section>
      <section className="panel" aria-label="Schedule">
        <h2 className="panel__title">Schedule</h2>
        <div className="field-pair">
          <Field
            label="Cron schedule (UTC)"
            hint={`${describeSchedule(input.schedule)}. Five fields: minute, hour, day, month, weekday.`}
          >
            <input
              className="field__control"
              required
              value={input.schedule}
              onChange={(event) => onChange({ schedule: event.target.value })}
            />
          </Field>
          <Field
            label="Recovery window (days)"
            hint="How far back you can restore. Older copies are deleted from the storage."
          >
            <input
              className="field__control"
              type="number"
              min="1"
              required
              value={input.retentionDays || ''}
              onChange={(event) => onChange({ retentionDays: Number(event.target.value) })}
            />
          </Field>
        </div>
      </section>
      {databaseField && children}
    </fieldset>
  )
}

function BackupSummary({ input, children }: { input: BackupPolicyDraft; children: ReactNode }) {
  const destinations = useDestinations()
  const storage = destinations.resource?.find((item) => item.id === input.destinationId)
  return (
    <section className="panel create-layout__summary" aria-label="What will happen">
      <h2 className="panel__title">What will happen</h2>
      <dl className="create-summary">
        <div>
          <dt>Copies</dt>
          <dd>
            {describeSchedule(input.schedule)}
            {storage && ` to ${storage.name}`}
          </dd>
        </div>
        <div>
          <dt>Changes between copies (WAL)</dt>
          <dd>Saved all the time, so you can restore any moment</dd>
        </div>
        <div>
          <dt>Kept for</dt>
          <dd>{input.retentionDays ? `${input.retentionDays} days` : 'Not chosen yet'}</dd>
        </div>
      </dl>
      {children}
    </section>
  )
}
