// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState } from 'react'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { catalogId } from '../../shell/workspaceState'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { RelativeTime } from '../../ui/RelativeTime'
import { BackupConfirmation } from './BackupConfirmation'
import { sameArchive, stillHolds } from './confirmations'
import { CopiesTable } from './CopiesTable'
import { policyType, setupHref } from './pages'
import { backupPermissions } from './permissions'
import type { ProtectedDatabase } from './protection'
import { describeSchedule, formatMoment } from './texts'
import type { BackupArchive } from './types'
import { useBackupWrites } from './useBackupWrites'
import { useBackupClient, useCopies, useDestinations, type Protection } from './useProtection'

export function DatabaseOverview({
  database,
  archives,
}: {
  database: ProtectedDatabase
  archives: Protection['archives']
}) {
  const { tenant, navigation } = useAppServices()
  const { policy, current, retired, name } = database
  const destinations = useDestinations()
  const { catalog, copies } = useCopies(current)
  const readCopies = catalog.refresh
  // The list of copies has no regular read, so the page asks for it when the policy has a newer one.
  const lastCopyAt = policy?.lastSuccessfulBackupAt
  const listedFor = useRef(lastCopyAt)
  useEffect(() => {
    if (listedFor.current === lastCopyAt) return
    listedFor.current = lastCopyAt
    void readCopies()
  }, [lastCopyAt, readCopies])
  // A policy that was set up elsewhere can arrive before its archive.
  const incomplete = Boolean(policy && !current)
  const readArchives = archives.refresh
  useEffect(() => {
    if (incomplete) void readArchives()
  }, [incomplete, readArchives])
  const [detailsOpen, setDetailsOpen] = useState(false)
  const storage = destinations.resource?.find((item) => item.id === policy?.destinationId)
  const oldest = copies?.at(-1)
  const canWrite = tenant.can(backupPermissions.write, {
    resourceGroupId: database.resourceGroupId,
  })
  if (!policy && database.state === 'unknown')
    return (
      <EmptyState
        title={
          tenant.accessUnknown
            ? 'Checking your access…'
            : 'Your access does not show the backups of this database.'
        }
      />
    )
  if (!policy && !retired.length)
    return (
      <EmptyState title={`${name} has no backups`}>
        <p>If the database or its data is lost, nothing can bring it back.</p>
        {canWrite && (
          <a className="button button--primary" href={setupHref(navigation, database.id)}>
            Set up backups
          </a>
        )}
      </EmptyState>
    )
  return (
    <>
      {incomplete && <EmptyState title="Loading the copies of these backups…" />}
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
                  ) : copies ? (
                    'After the first copy'
                  ) : catalog.failure ? (
                    'Not known: the copies could not be read'
                  ) : (
                    'Reading copies…'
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
              <div className="panel__header">
                <h2 className="panel__title">
                  Copies{copies && copies.length > 0 && ` (${copies.length})`}
                </h2>
                <Button aria-label="Refresh copies" onClick={() => void readCopies()}>
                  Refresh
                </Button>
              </div>
              <CopiesTable archive={current} databaseId={database.id} />
            </section>
            <section className="panel" aria-label="How they are kept">
              <div className="panel__header">
                <h2 className="panel__title">How they are kept</h2>
                {canEditDesiredConfiguration(canWrite && !policy.deleting, policy.gitOps) && (
                  <a href={navigation.href('backups', database.id, 'configuration')}>Change</a>
                )}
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
          archives={archives}
          // Nothing of a deleted database is left to show after its last copies.
          last={!policy && !database.cluster && retired.length === 1}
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
            // Two runs in the repeated hour of a clock change look the same in local time.
            [
              'Next copy (UTC)',
              policy?.nextScheduledAt && new Date(policy.nextScheduledAt).toISOString(),
            ],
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
  archives,
  last,
  initiallyOpen,
  storage,
}: {
  archive: BackupArchive
  archives: Protection['archives']
  last: boolean
  initiallyOpen: boolean
  storage?: string
}) {
  const { tenant, navigation } = useAppServices()
  const [open, setOpen] = useState(initiallyOpen)
  const [removing, setRemoving] = useState<BackupArchive>()
  const { client } = useBackupClient()
  const writes = useBackupWrites(archive.resourceGroupId)
  const canRemove = tenant.can(backupPermissions.archivesForget, {
    resourceGroupId: archive.resourceGroupId,
  })
  if (removing && !canRemove) setRemoving(undefined)
  return (
    <>
      <Disclosure
        title={`Earlier copies in ${storage ?? 'another storage'}`}
        open={open}
        onToggle={setOpen}
      >
        <p>
          vPole adds no copies here and does not delete them. They can be restored until you remove
          them from vPole.
        </p>
        <CopiesTable archive={archive} databaseId={archive.resourceId} />
        {canRemove && <Button onClick={() => setRemoving(archive)}>Remove from vPole</Button>}
      </Disclosure>
      {removing && (
        <BackupConfirmation
          title={`Remove the earlier copies of ${archive.resourceName}?`}
          confirmLabel="Remove from vPole"
          writes={writes}
          unchanged={
            !removing.active && stillHolds(archives, (item) => sameArchive(item, removing))
          }
          onCancel={() => setRemoving(undefined)}
          onConfirm={() =>
            writes.run((signal) => client.forgetArchive(removing.id, signal), {
              message: `The earlier copies of ${removing.resourceName} were removed from vPole.`,
              accepted: () => {
                setRemoving(undefined)
                if (last)
                  navigation.openResource(
                    { resourceTypeId: policyType, resourceId: catalogId },
                    { replace: true },
                  )
              },
            })
          }
        >
          <p>
            vPole forgets where these copies are and can never restore them again. The files stay in
            {storage ? ` ${storage}` : ' the storage'}; delete them there yourself if you do not
            need them.
          </p>
        </BackupConfirmation>
      )}
    </>
  )
}
