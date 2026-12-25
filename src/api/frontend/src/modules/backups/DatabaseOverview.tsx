// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, EmptyState } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { RelativeTime } from '../../ui/RelativeTime'
import { CopiesTable } from './CopiesTable'
import { backupPermissions } from './permissions'
import type { ProtectedDatabase } from './protection'
import { describeSchedule, formatMoment } from './texts'
import type { BackupArchive } from './types'
import { useCopies, useDestinations } from './useProtection'

export function DatabaseOverview({
  database,
  pageId,
}: {
  database: ProtectedDatabase
  pageId: string
}) {
  const { tenant, navigation } = useAppServices()
  const { policy, current, retired, name } = database
  const destinations = useDestinations()
  const { copies } = useCopies(current)
  const [detailsOpen, setDetailsOpen] = useState(false)
  const storage = destinations.resource?.find((item) => item.id === policy?.destinationId)
  const oldest = copies?.at(-1)
  if (!policy && !retired.length)
    return (
      <EmptyState title={`${name} has no backups`}>
        <p>If the database or its data is lost, nothing can bring it back.</p>
        {tenant.can(backupPermissions.write, { resourceGroupId: database.resourceGroupId }) && (
          <a
            className="button button--primary"
            href={`${navigation.href('backups', 'create')}?database=${encodeURIComponent(database.id)}`}
          >
            Set up backups
          </a>
        )}
      </EmptyState>
    )
  return (
    <>
      {policy && current && (
        <>
          <section className="panel" aria-label="What you can get back">
            <h2 className="panel__title">What you can get back</h2>
            <dl className="web-service-facts backup-answer">
              <div>
                <dt>Last good copy</dt>
                <dd>
                  {policy.lastSuccessfulBackupAt ? (
                    <>
                      <RelativeTime at={policy.lastSuccessfulBackupAt} />
                      <span className="field__hint">
                        {formatMoment(policy.lastSuccessfulBackupAt)}
                      </span>
                    </>
                  ) : (
                    'None yet'
                  )}
                </dd>
              </div>
              <div>
                <dt>Any moment since</dt>
                <dd>
                  {!current.supportsPointInTimeRecovery ? (
                    'Only the copies themselves'
                  ) : oldest ? (
                    <>
                      {formatMoment(oldest.completedAt)}
                      <span className="field__hint">
                        {policy.walArchivingStatus === 'Healthy'
                          ? 'vPole also saves every change between copies (WAL)'
                          : 'Changes between copies (WAL) may be missing'}
                      </span>
                    </>
                  ) : (
                    'After the first copy'
                  )}
                </dd>
              </div>
              <div>
                <dt>Next copy</dt>
                <dd>
                  {policy.nextScheduledAt
                    ? formatMoment(policy.nextScheduledAt)
                    : policy.suspended
                      ? 'Paused'
                      : 'Not known yet'}
                  <span className="field__hint">{describeSchedule(policy.schedule)}</span>
                </dd>
              </div>
            </dl>
          </section>
          <div className="page-columns">
            <section className="panel" aria-label="Copies">
              <h2 className="panel__title">
                Copies{copies && copies.length > 0 && ` (${copies.length})`}
              </h2>
              <CopiesTable archive={current} databaseId={pageId} />
            </section>
            <section className="panel" aria-label="How they are kept">
              <div className="panel__header">
                <h2 className="panel__title">How they are kept</h2>
                <a href={navigation.href('backups', pageId, 'configuration')}>Change</a>
              </div>
              <dl className="create-summary">
                <div>
                  <dt>Storage</dt>
                  <dd>
                    {storage ? (
                      <a href={navigation.href('backup-storage', storage.id)}>{storage.name}</a>
                    ) : (
                      policy.destinationId
                    )}
                  </dd>
                </div>
                <div>
                  <dt>Schedule</dt>
                  <dd>{describeSchedule(policy.schedule)}</dd>
                </div>
                <div>
                  <dt>Recovery window</dt>
                  <dd>
                    {policy.retentionDays} days. Older copies are deleted when they are no longer
                    needed for it.
                  </dd>
                </div>
              </dl>
            </section>
          </div>
        </>
      )}
      {retired.map((archive, index) => (
        <RetiredCopies
          key={archive.id}
          archive={archive}
          pageId={pageId}
          // Without a policy these copies are what the page is about.
          initiallyOpen={!policy && index === 0}
          storage={destinations.resource?.find((item) => item.id === archive.destinationId)?.name}
        />
      ))}
      <Disclosure title="Technical details" open={detailsOpen} onToggle={setDetailsOpen}>
        <dl className="web-service-facts">
          {[
            ['Policy', policy && `${policy.name} (${policy.id})`],
            ['Policy revision', policy && `${policy.revision}, applied ${policy.appliedRevision}`],
            ['Schedule', policy?.schedule],
            ['WAL archiving', policy && (policy.walArchivingStatus ?? 'Unknown')],
            ['Archive', current?.id],
            ['Server name in the storage', current?.serverName],
          ]
            .filter(([, value]) => value)
            .map(([label, value]) => (
              <div key={label}>
                <dt>{label}</dt>
                <dd>{value}</dd>
              </div>
            ))}
        </dl>
      </Disclosure>
    </>
  )
}

/** Copies that no policy adds to any more, after a change of the storage or the end of the backups. */
function RetiredCopies({
  archive,
  pageId,
  initiallyOpen,
  storage,
}: {
  archive: BackupArchive
  pageId: string
  initiallyOpen: boolean
  storage?: string
}) {
  const { tenant } = useAppServices()
  const [open, setOpen] = useState(initiallyOpen)
  const [removing, setRemoving] = useState(false)
  const canRemove = tenant.can(backupPermissions.archivesForget, {
    resourceGroupId: archive.resourceGroupId,
  })
  return (
    <Disclosure
      title={`Earlier copies in ${storage ?? 'another storage'}`}
      open={open}
      onToggle={setOpen}
    >
      <p>
        vPole adds no copies here and does not delete them. They can be restored until you remove
        them from vPole.
      </p>
      <CopiesTable archive={archive} databaseId={pageId} />
      {canRemove && <Button onClick={() => setRemoving(true)}>Remove from vPole</Button>}
      {removing && (
        <ConfirmationDialog
          title={`Remove the earlier copies of ${archive.resourceName}?`}
          confirmLabel="Remove from vPole"
          onCancel={() => setRemoving(false)}
          onConfirm={() => setRemoving(false)}
        >
          vPole forgets where these copies are and can never restore them again. The files stay in
          {storage ? ` ${storage}` : ' the storage'}; delete them there yourself if you do not need
          them.
        </ConfirmationDialog>
      )}
    </Disclosure>
  )
}
