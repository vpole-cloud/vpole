// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { backupPolicyConfiguration, isBackupPolicyDirty } from './configurationModel'
import { backupPermissions } from './permissions'
import type { ProtectedDatabase } from './protection'
import { describeSchedule } from './texts'
import { useDestinations } from './useProtection'

/** A name that the API accepts, made from the name of the database. */
const policyName = (database: string) =>
  `${database
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+|-+$/g, '')
    .slice(0, 50)}-backups`.replace(/^-/, '')

/** Where, when and for how long: the same fields for new backups and for a change. */
export function BackupForm({
  database,
  candidates,
  onDatabase,
}: {
  database?: ProtectedDatabase
  /** The databases to choose from; without them the form changes the policy of `database`. */
  candidates?: readonly ProtectedDatabase[]
  onDatabase?: (id: string) => void
}) {
  const { tenant, navigation } = useAppServices()
  const destinations = useDestinations()
  const [state, setState] = useState(() => backupPolicyConfiguration(database?.policy))
  const [moreOpen, setMoreOpen] = useState(false)
  const input = state.draft
  const set = (changes: Partial<typeof input>) =>
    setState({ ...state, draft: { ...input, ...changes } })
  useUnsavedChanges(isBackupPolicyDirty(state), 'Backups')
  // Backups work only with a storage in the resource group of the database.
  const storages = (destinations.resource ?? []).filter(
    (item) =>
      item.id === input.destinationId ||
      (item.resourceGroupId === database?.resourceGroupId &&
        tenant.can(backupPermissions.write, { resourceGroupId: item.resourceGroupId })),
  )
  const storage = storages.find((item) => item.id === input.destinationId)
  const moved = Boolean(database?.policy && database.policy.destinationId !== input.destinationId)
  const name = input.name || (database && policyName(database.name)) || ''
  return (
    <form className="create-layout" onSubmit={(event) => event.preventDefault()}>
      <div className="create-layout__fields">
        <section className="panel" aria-label="Backups">
          <h2 className="panel__title">{candidates ? 'Database and storage' : 'Storage'}</h2>
          <RequiredFieldsNote />
          <div className="field-pair">
            {candidates && (
              <Field label="Database" hint="Only databases without backups are listed.">
                <select
                  className="field__control"
                  required
                  value={database?.id ?? ''}
                  onChange={(event) => onDatabase?.(event.target.value)}
                >
                  <option value="">Select a database</option>
                  {candidates.map((item) => (
                    <option key={item.id} value={item.id}>
                      {item.name}
                    </option>
                  ))}
                </select>
              </Field>
            )}
            <Field
              label="Storage"
              hint="Only storage in the resource group of the database can be used."
              note={
                database && destinations.resource && !storages.length ? (
                  <span className="field-missing">
                    This resource group has no storage.{' '}
                    <a href={navigation.href('backup-storage', 'create')}>Connect storage</a>
                  </span>
                ) : undefined
              }
            >
              <select
                className="field__control"
                required
                value={input.destinationId}
                onChange={(event) => set({ destinationId: event.target.value })}
              >
                <option value="">
                  {database ? 'Select a storage' : 'Select a database first'}
                </option>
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
              New copies go to {storage?.name ?? 'the new storage'}, starting with a full one. The
              copies that exist stay where they are and can still be restored.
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
                onChange={(event) => set({ schedule: event.target.value })}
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
                value={input.retentionDays}
                onChange={(event) => set({ retentionDays: Number(event.target.value) })}
              />
            </Field>
          </div>
        </section>
        {candidates && (
          <Disclosure title="More settings" open={moreOpen} onToggle={setMoreOpen}>
            <Field
              label="Policy name"
              hint="The name of these backups for Git and the API. It cannot change later."
            >
              <input
                className="field__control"
                required
                value={name}
                onChange={(event) => set({ name: event.target.value })}
              />
            </Field>
          </Disclosure>
        )}
      </div>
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
            <dd>{input.retentionDays} days</dd>
          </div>
        </dl>
        <div className="create-layout__actions">
          <Button variant="primary" type="submit">
            {candidates ? 'Set up backups' : 'Save changes'}
          </Button>
          {candidates && (
            <a className="button" href={navigation.href('backups')}>
              Cancel
            </a>
          )}
        </div>
      </section>
    </form>
  )
}
