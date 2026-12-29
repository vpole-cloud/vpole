// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState } from 'react'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useCluster } from '../../data/useCluster'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import { Disclosure } from '../../ui/Disclosure'
import { BackupConfirmation } from './BackupConfirmation'
import { sameArchive, stillHolds } from './confirmations'
import { policyType } from './pages'
import type { ProtectedDatabase } from './protection'
import { RestoreProfileField } from './RestoreProfileField'
import { formatMoment } from './texts'
import type { BackupArchive, BackupRestoreInput } from './types'
import { useBackupWrites } from './useBackupWrites'
import { useBackupClient, useCopies, useDestinations, type Protection } from './useProtection'
import { useRestoreProfiles } from './useRestoreProfiles'

/** The offset of the reader's clock, such as "GMT+2"; it can change with the date. */
const offsetAt = (at: number) =>
  new Intl.DateTimeFormat('en', { timeZoneName: 'shortOffset' })
    .formatToParts(at)
    .find(({ type }) => type === 'timeZoneName')?.value
/** The value of a `datetime-local` control for an instant, on the clock of the reader. */
const localInput = (at: number) => {
  const date = new Date(at)
  return new Date(at - date.getTimezoneOffset() * 60000).toISOString().slice(0, 19)
}

const originalProfiles = { computeProfileId: '', storageProfileId: '' }

/** What the open confirmation asks about, exactly as it is sent. */
interface PendingRestore {
  archive: BackupArchive
  command: BackupRestoreInput
  /** The moment of the restored state. */
  at: string
  compute: string
  storage: string
  storageGiB: number
}

/** A new database from a copy, or from the state at a chosen time. */
export function RestoreForm({
  database,
  archives: archiveQuery,
  active,
  onDirtyChange,
}: {
  database: ProtectedDatabase
  archives: Protection['archives']
  /** The section is shown; it stays mounted to keep a draft. */
  active: boolean
  onDirtyChange: (dirty: boolean) => void
}) {
  const { navigation } = useAppServices()
  const { client } = useBackupClient()
  const now = useNow()
  const destinations = useDestinations()
  const archives = [database.current, ...database.retired].filter(
    (item): item is BackupArchive => item !== undefined,
  )
  const [archiveId, setArchiveId] = useState('')
  const [mode, setMode] = useState<'copy' | 'time'>('copy')
  const [copyId, setCopyId] = useState('')
  const [time, setTime] = useState('')
  const [name, setName] = useState('')
  const [size, setSize] = useState('')
  const [selection, setSelection] = useState(originalProfiles)
  const [moreOpen, setMoreOpen] = useState(false)
  const [pending, setPending] = useState<PendingRestore>()
  const chooseArchive = (id: string) => {
    setArchiveId(id)
    setCopyId('')
    setSize('')
    setSelection(originalProfiles)
  }
  const archive = archives.find((item) => item.id === archiveId) ?? archives[0]
  // "Restore" beside a copy names the copy in the address, also when this form is already open behind
  // another section.
  const [followed, setFollowed] = useState('')
  const link = active ? navigation.search : ''
  if (followed !== link) {
    setFollowed(link)
    const params = new URLSearchParams(link)
    const copy = params.get('copy')
    if (copy) {
      const from = params.get('from') ?? ''
      if (from !== archive.id) chooseArchive(from)
      setCopyId(copy)
      setMode('copy')
    }
  }
  const { catalog, copies } = useCopies(archive)
  const profiles = useRestoreProfiles(archive, selection)
  const cluster = useCluster(active)
  const writes = useBackupWrites(archive.resourceGroupId)
  // The same key goes with every attempt of one restore, so a retry cannot create a second database.
  const commandKeys = useRef(new Map<string, string>())
  const unavailable = profiles.compute.originalUnavailable || profiles.storage.originalUnavailable
  const byTime = mode === 'time' && archive.supportsPointInTimeRecovery
  const dirty = Boolean(name || time || size)
  useUnsavedChanges(dirty, `Restore of ${database.name}`)
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const listed = copies?.find((item) => item.backupId === copyId)
  // A copy that was chosen and is gone is not replaced by another one behind the user's back.
  const copy = copyId ? listed : copies?.[0]
  const oldest = copies?.at(-1)
  const target = byTime ? time && new Date(time).toISOString() : copy?.completedAt
  const base =
    byTime && target
      ? copies?.find((item) => Date.parse(item.completedAt) <= Date.parse(target))
      : copy
  const sizeAccepted =
    !size || (Number.isInteger(Number(size)) && Number(size) >= archive.storageGiB)
  const storageName = (item: BackupArchive) =>
    destinations.resource?.find((entry) => entry.id === item.destinationId)?.name ?? item.serverName
  const from = !target
    ? 'Select a time'
    : byTime
      ? `The state of ${formatMoment(target)}`
      : `The copy of ${formatMoment(target)}`
  const ready =
    Boolean(target && base) &&
    sizeAccepted &&
    profiles.compute.ready &&
    profiles.storage.ready &&
    hasHealthyCurrentQueryData(catalog)
  // What needs an answer or an explanation cannot stay in a closed panel.
  const settingsOpen =
    moreOpen ||
    unavailable ||
    !sizeAccepted ||
    Boolean(profiles.compute.error || profiles.storage.error)
  const asOriginal =
    (!size || Number(size) === archive.storageGiB) &&
    !profiles.compute.requestedId &&
    !profiles.storage.requestedId
  const alive = database.cluster !== null
  const review = () => {
    // The browser explains a name that does not match the pattern of the input.
    if (!ready || !target || !base || !isResourceName(name) || cluster.paused) return
    const choice = {
      ...(byTime ? { targetTime: target } : { backupId: base.backupId }),
      name,
      confirmed: true,
      ...(size && { storageGiB: Number(size) }),
      ...(profiles.compute.requestedId && { computeProfileId: profiles.compute.requestedId }),
      ...(profiles.storage.requestedId && { storageProfileId: profiles.storage.requestedId }),
    }
    const identity = JSON.stringify([archive.id, choice])
    const idempotencyKey = commandKeys.current.get(identity) ?? crypto.randomUUID()
    commandKeys.current.set(identity, idempotencyKey)
    writes.clearError()
    setPending({
      archive,
      command: { ...choice, idempotencyKey } as BackupRestoreInput,
      at: target,
      compute: profiles.compute.selected,
      storage: profiles.storage.selected,
      storageGiB: Number(size) || archive.storageGiB,
    })
  }
  const restore = ({ archive, command }: PendingRestore) =>
    writes.run((signal) => client.restore(archive.id, command, signal), {
      message: `vPole is restoring ${database.name} to ${command.name}.`,
      accepted: () => {
        commandKeys.current.clear()
        setPending(undefined)
        setName('')
        setTime('')
        setSize('')
        // The history shows the progress and then the link to the new database.
        navigation.openResource({
          resourceTypeId: policyType,
          resourceId: database.id,
          section: 'history',
        })
      },
    })
  const unchanged = (selected: PendingRestore) =>
    stillHolds(archiveQuery, (item) => sameArchive(item, selected.archive)) &&
    stillHolds(catalog, (item) =>
      selected.command.backupId !== undefined
        ? item.backupId === selected.command.backupId && item.completedAt === selected.at
        : Date.parse(item.completedAt) <= Date.parse(selected.at),
    )
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        review()
      }}
    >
      <ClusterPauseNotice
        cluster={cluster}
        onCheck={() => {
          void cluster.refresh()
          profiles.refresh()
        }}
      />
      <fieldset className="create-layout__fields" disabled={writes.busy || cluster.paused}>
        <section className="panel" aria-label="What to restore">
          <h2 className="panel__title">What to restore</h2>
          {catalog.failure && (
            <Notice tone="error">
              The copies could not be read from the storage: {catalog.failure}{' '}
              <Button onClick={() => void catalog.refresh()}>Try again</Button>
            </Notice>
          )}
          {archives.length > 1 && (
            <Field label="Copies from">
              <select
                className="field__control"
                value={archive.id}
                onChange={(event) => chooseArchive(event.target.value)}
              >
                {archives.map((item) => (
                  <option key={item.id} value={item.id}>
                    {storageName(item)}
                    {item.active ? '' : ' (earlier copies)'}
                  </option>
                ))}
              </select>
            </Field>
          )}
          {archive.supportsPointInTimeRecovery && (
            <ChoiceCards
              label="What to restore"
              value={mode}
              onChange={setMode}
              choices={[
                {
                  value: 'copy',
                  title: 'A copy',
                  description: 'The database as it was when the copy was completed.',
                },
                {
                  value: 'time',
                  title: 'A point in time',
                  description:
                    'Any moment between copies, for example a minute before a wrong change.',
                },
              ]}
            />
          )}
          {!byTime ? (
            <Field
              label="Copy"
              note={
                copyId &&
                copies &&
                !listed && (
                  <span className="field-error">
                    This copy is no longer in the storage. Select another one.
                  </span>
                )
              }
            >
              <select
                className="field__control"
                required
                value={copy?.backupId ?? ''}
                onChange={(event) => setCopyId(event.target.value)}
              >
                {!copy && (
                  <option value="">
                    {copies?.length
                      ? 'Select a copy'
                      : copies || catalog.failure
                        ? 'No copies'
                        : 'Loading…'}
                  </option>
                )}
                {copies?.map((item, index) => (
                  <option key={item.backupId} value={item.backupId}>
                    {formatMoment(item.completedAt)}
                    {index === 0 ? ' (newest)' : ''}
                  </option>
                ))}
              </select>
            </Field>
          ) : (
            <Field
              label="Date and time"
              hint={`In your time zone, ${offsetAt(target ? Date.parse(target) : now)}.${oldest ? ` The first copy is of ${formatMoment(oldest.completedAt)}; earlier times cannot be restored.` : ''}`}
              note={
                target &&
                copies &&
                !base && (
                  <span className="field-error">There is no copy from before this time.</span>
                )
              }
            >
              <input
                className="field__control"
                type="datetime-local"
                step="1"
                required
                min={oldest && localInput(Math.ceil(Date.parse(oldest.completedAt) / 1000) * 1000)}
                max={localInput(now)}
                value={time}
                onChange={(event) => setTime(event.target.value)}
              />
            </Field>
          )}
        </section>
        <section className="panel" aria-label="New database">
          <h2 className="panel__title">New database</h2>
          <RequiredFieldsNote />
          <Field
            label="Name"
            hint={`${resourceNameRule} ${
              alive
                ? `The data goes into a new database. ${database.name} keeps running and is not changed.`
                : 'The data goes into a new database.'
            }`}
          >
            <input
              className="field__control"
              required
              maxLength={resourceNameMaximumLength}
              pattern={resourceNamePattern}
              value={name}
              onChange={(event) => setName(event.target.value)}
            />
          </Field>
        </section>
        <Disclosure title="More settings" open={settingsOpen} onToggle={setMoreOpen}>
          <div className="field-pair">
            <Field
              label="Storage per instance (GiB)"
              note={
                !sizeAccepted && (
                  <span className="field-error">
                    Enter a whole number, at least {archive.storageGiB}.
                  </span>
                )
              }
              hint={`Optional. Without it, ${archive.storageGiB} GiB as in the original, which is also the least.`}
            >
              <input
                className="field__control"
                type="number"
                min={archive.storageGiB}
                step="1"
                value={size}
                onChange={(event) => setSize(event.target.value)}
              />
            </Field>
            <RestoreProfileField
              label="Compute profile"
              choice={profiles.compute}
              disabled={false}
              onSelect={(computeProfileId) => setSelection({ ...selection, computeProfileId })}
            />
            <RestoreProfileField
              label="Storage profile"
              choice={profiles.storage}
              disabled={false}
              onSelect={(storageProfileId) => setSelection({ ...selection, storageProfileId })}
            />
          </div>
        </Disclosure>
        {!settingsOpen && (
          <p className="field__hint">
            {asOriginal ? 'As in the original' : 'Changed from the original'}:{' '}
            {size || archive.storageGiB} GiB per instance, {profiles.compute.selected},{' '}
            {profiles.storage.selected}.
          </p>
        )}
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be created">
        <h2 className="panel__title">What will be created</h2>
        <dl className="create-summary">
          <div>
            <dt>New database</dt>
            <dd>{name || 'No name yet'}</dd>
          </div>
          <div>
            <dt>Data</dt>
            <dd>{from}</dd>
          </div>
          <div>
            <dt>Password</dt>
            <dd>A new one. You find it on the page of the new database.</dd>
          </div>
          {alive && (
            <div>
              <dt>{database.name}</dt>
              <dd>
                Stays as it is. Your services use it until you connect them to the new database.
              </dd>
            </div>
          )}
        </dl>
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={writes.busy || cluster.paused || (!ready && Boolean(name))}
          >
            Restore to a new database
          </Button>
        </div>
      </section>
      {pending && (
        <BackupConfirmation
          title={`Restore to ${pending.command.name}?`}
          confirmLabel="Create and restore"
          writes={writes}
          unchanged={unchanged(pending)}
          onCancel={() => setPending(undefined)}
          onConfirm={() => restore(pending)}
        >
          <p>
            vPole creates the new database {pending.command.name} with{' '}
            {pending.command.backupId !== undefined ? 'the copy' : 'the state'} of {database.name}{' '}
            from {formatMoment(pending.at)}.{alive && ` ${database.name} is not changed.`}
          </p>
          <p>
            Compute profile: {pending.compute}. Storage profile: {pending.storage},{' '}
            {pending.storageGiB} GiB per instance. It counts towards the quota of the tenant.
          </p>
        </BackupConfirmation>
      )}
    </form>
  )
}
