// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { Notice } from '../../ui/components'
import { useAppServices } from '../../shell/AppContext'
import type { ProtectedDatabase } from './protection'
import { failureText, formatMoment } from './texts'

/** What is wrong with the backups of a database, what still works and what happens next. */
export function ProtectionNotices({ database }: { database: ProtectedDatabase }) {
  const { policy } = database
  return (
    <>
      <GitOwnershipNotice status={policy?.gitOps} />
      <Problem database={database} />
    </>
  )
}

function Problem({ database: { state, policy, lastCopy, name } }: { database: ProtectedDatabase }) {
  const { navigation } = useAppServices()
  const next = policy?.nextScheduledAt && formatMoment(policy.nextScheduledAt)
  // An empty time alone does not mean that nothing is planned: the API also leaves it out until the
  // cluster reports the schedule.
  const nextAttempt = next
    ? `vPole tries again on ${next}, or when you choose “Back up now”.`
    : policy?.suspended
      ? 'The schedule is paused, so no other copy is planned. Choose “Back up now” after you remove the cause.'
      : 'vPole tries again at the next planned time, which is not known yet, or when you choose “Back up now”.'
  switch (state) {
    case 'setup-failed':
      return (
        <Notice tone="error">
          <p>
            <strong>vPole cannot set up these backups.</strong> {failureText(policy!.failureCode!)}{' '}
            <code>{policy!.failureCode}</code>
          </p>
          <p>vPole tries again every 30 seconds.</p>
        </Notice>
      )
    case 'copy-failed':
      return (
        <Notice tone="error">
          <p>
            <strong>
              The copy of {formatMoment(lastCopy!.createdAt)}{' '}
              {lastCopy!.state === 'Interrupted' ? 'did not finish' : 'failed'}.
            </strong>{' '}
            {lastCopy!.failureCode && (
              <>
                {failureText(lastCopy!.failureCode)} <code>{lastCopy!.failureCode}</code>
              </>
            )}
          </p>
          <p>
            {policy!.lastSuccessfulBackupAt
              ? `You can still restore the copy of ${formatMoment(policy!.lastSuccessfulBackupAt)}. `
              : `There is no copy to restore ${name} from. `}
            {nextAttempt}{' '}
            <a href={navigation.href('backup-storage', policy!.destinationId)}>Open the storage</a>
          </p>
        </Notice>
      )
    case 'changes-missing':
      return (
        <Notice tone="warning">
          <p>
            <strong>Changes after the last copy do not reach the storage.</strong> The copy of{' '}
            {formatMoment(policy!.lastSuccessfulBackupAt!)} can be restored, but a later moment may
            not. vPole keeps trying.
          </p>
        </Notice>
      )
    case 'no-copy':
      return (
        <Notice tone="error">
          <p>
            <strong>{name} cannot be restored yet.</strong>{' '}
            {next
              ? `The first copy starts on ${next}. Choose “Back up now” to have it earlier.`
              : policy!.suspended
                ? 'The schedule is paused, so no copy is planned. Choose “Back up now” to make the first one.'
                : 'The time of the first copy is not known yet. Choose “Back up now” to have it earlier.'}
          </p>
        </Notice>
      )
    case 'overdue':
      return (
        <Notice tone="error">
          <p>
            <strong>The last good copy is older than the schedule allows.</strong> You can still
            restore the copy of {formatMoment(policy!.lastSuccessfulBackupAt!)}.{' '}
            {next
              ? `The next copy is planned for ${next}. Choose “Back up now” to have it earlier.`
              : 'Choose “Back up now” to make one.'}
          </p>
        </Notice>
      )
    case 'stopping':
      return (
        <Notice tone={policy!.failureCode ? 'error' : 'info'}>
          <p>vPole is stopping these backups. The copies that exist are kept.</p>
          {policy!.failureCode && (
            <p>
              It has not succeeded yet: {failureText(policy!.failureCode)}{' '}
              <code>{policy!.failureCode}</code> vPole keeps trying.
            </p>
          )}
        </Notice>
      )
    case 'paused':
      return (
        <Notice>
          The schedule is paused, so no new copies are made. Changes of the database are still
          saved, and the copies are kept as configured.
        </Notice>
      )
    case 'deleted':
      return policy ? (
        <Notice>
          The database is deleted, so no new copies are made. They go on by themselves after a
          restore of the database. The copies that exist are kept.
        </Notice>
      ) : null
    case 'first-copy':
    case 'protected':
    case 'stopped':
    case 'unprotected':
    case 'unknown':
      return null
  }
}
