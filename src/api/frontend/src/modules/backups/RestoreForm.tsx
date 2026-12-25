// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { Button, ConfirmationDialog, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import type { ProtectedDatabase } from './protection'
import { RestoreProfileField } from './RestoreProfileField'
import { formatMoment } from './texts'
import type { BackupArchive } from './types'
import { useCopies, useDestinations } from './useProtection'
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

export function RestoreForm({ database }: { database: ProtectedDatabase }) {
  const { navigation } = useAppServices()
  const params = new URLSearchParams(navigation.search)
  const archives = [database.current, ...database.retired].filter(
    (item): item is BackupArchive => item !== undefined,
  )
  const [archiveId, setArchiveId] = useState(params.get('from') ?? '')
  const archive = archives.find((item) => item.id === archiveId) ?? archives[0]
  return (
    <RestoreFromArchive
      key={archive.id}
      database={database}
      archive={archive}
      archives={archives}
      onArchive={setArchiveId}
      preselected={params.get('copy') ?? ''}
    />
  )
}

function RestoreFromArchive({
  database,
  archive,
  archives,
  onArchive,
  preselected,
}: {
  database: ProtectedDatabase
  archive: BackupArchive
  archives: BackupArchive[]
  onArchive: (id: string) => void
  preselected: string
}) {
  const { catalog, copies } = useCopies(archive)
  const now = useNow()
  const destinations = useDestinations()
  const [mode, setMode] = useState<'copy' | 'time'>('copy')
  const [copyId, setCopyId] = useState(preselected)
  const [time, setTime] = useState('')
  const [name, setName] = useState('')
  const [size, setSize] = useState('')
  const [selection, setSelection] = useState({ computeProfileId: '', storageProfileId: '' })
  const profiles = useRestoreProfiles(archive, selection)
  const [moreOpen, setMoreOpen] = useState(false)
  const [confirming, setConfirming] = useState(false)
  const unavailable = profiles.compute.originalUnavailable || profiles.storage.originalUnavailable
  useUnsavedChanges(Boolean(name || time || size), 'Restore')
  const copy = copies?.find((item) => item.backupId === copyId) ?? copies?.[0]
  const oldest = copies?.at(-1)
  const target = mode === 'time' ? time && new Date(time).toISOString() : copy?.completedAt
  const base =
    mode === 'time' && target
      ? copies?.find((item) => Date.parse(item.completedAt) <= Date.parse(target))
      : copy
  const storageName = (item: BackupArchive) =>
    destinations.resource?.find((entry) => entry.id === item.destinationId)?.name ?? item.serverName
  const from = !target
    ? 'Select a time'
    : mode === 'time'
      ? `The state of ${formatMoment(target)}`
      : `The copy of ${formatMoment(target)}`
  const ready =
    Boolean(name.trim() && target && base) && profiles.compute.ready && profiles.storage.ready
  const alive = database.cluster !== null
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        if (ready) setConfirming(true)
      }}
    >
      <div className="create-layout__fields">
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
                onChange={(event) => onArchive(event.target.value)}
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
          {mode === 'copy' ? (
            <Field label="Copy">
              <select
                className="field__control"
                required
                value={copy?.backupId ?? ''}
                onChange={(event) => setCopyId(event.target.value)}
              >
                {!copy && <option value="">{copies ? 'No copies' : 'Loading…'}</option>}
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
            hint={
              alive
                ? `The data goes into a new database. ${database.name} keeps running and is not changed.`
                : 'The data goes into a new database.'
            }
          >
            <input
              className="field__control"
              required
              value={name}
              onChange={(event) => setName(event.target.value)}
            />
          </Field>
        </section>
        <Disclosure title="More settings" open={moreOpen || unavailable} onToggle={setMoreOpen}>
          <div className="field-pair">
            <Field
              label="Storage per instance (GiB)"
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
        {!moreOpen && !unavailable && (
          <p className="field__hint">
            As in the original: {size || archive.storageGiB} GiB per instance,{' '}
            {profiles.compute.selected}, {profiles.storage.selected}.
          </p>
        )}
      </div>
      <section className="panel create-layout__summary" aria-label="What will be created">
        <h2 className="panel__title">What will be created</h2>
        <dl className="create-summary">
          <div>
            <dt>New database</dt>
            <dd>{name.trim() || 'No name yet'}</dd>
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
          <Button variant="primary" type="submit" disabled={!ready && Boolean(name.trim())}>
            Restore to a new database
          </Button>
        </div>
      </section>
      {confirming && target && (
        <ConfirmationDialog
          title={`Restore to ${name.trim()}?`}
          confirmLabel="Create and restore"
          onCancel={() => setConfirming(false)}
          onConfirm={() => setConfirming(false)}
        >
          <p>
            vPole creates the new database {name.trim()} with{' '}
            {mode === 'time' ? 'the state' : 'the copy'} of {database.name} from{' '}
            {formatMoment(target)}
            {alive && `. ${database.name} is not changed`}.
          </p>
          <p>
            Compute profile: {profiles.compute.selected}. Storage profile:{' '}
            {profiles.storage.selected}. It counts towards the quota of the tenant.
          </p>
        </ConfirmationDialog>
      )}
    </form>
  )
}
