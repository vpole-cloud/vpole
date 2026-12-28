// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { BackupDestination, BackupOperation } from './types'

const moment = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' })
/** A date and time of the reader's clock. */
export const formatMoment = (at: string) => moment.format(new Date(at))

export const storageLocation = ({ endpoint, bucket, prefix }: BackupDestination) =>
  `${endpoint.replace(/^https:\/\//, '')}/${bucket}${prefix && `/${prefix}`}`

const weekdays = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday']

/** A cron schedule in words when it is a simple one, otherwise the expression itself. */
export function describeSchedule(schedule: string) {
  const [minute, hour, day, month, weekday, ...rest] = schedule.trim().split(/\s+/)
  const number = (value: string | undefined, below: number) =>
    value !== undefined && /^\d{1,2}$/.test(value) && Number(value) < below
  if (rest.length || !number(minute, 60) || day !== '*' || month !== '*') return `“${schedule}”`
  if (hour === '*' && weekday === '*') return `Every hour at minute ${Number(minute)}`
  if (!number(hour, 24)) return `“${schedule}”`
  const time = `${hour.padStart(2, '0')}:${minute.padStart(2, '0')} UTC`
  if (weekday === '*') return `Every day at ${time}`
  return number(weekday, 8) ? `Every ${weekdays[Number(weekday) % 7]} at ${time}` : `“${schedule}”`
}

export const operationKinds: Record<BackupOperation['kind'], string> = {
  Backup: 'Manual copy',
  ScheduledBackup: 'Scheduled copy',
  Restore: 'Restore',
}

/** What a person can do about a failure; the code follows it for a search or a report. */
const failures: Record<string, string> = {
  'backup-storage-access-denied': 'The storage refused the credentials.',
  'backup-storage-unreachable': 'The storage could not be reached.',
  'backup-plugin-unavailable': 'The backup plugin of the cluster is not available.',
  'backup-plugin-not-ready': 'The backup plugin of the cluster is not ready yet.',
  'backup-catalog-access-denied': 'The storage refused the credentials.',
  'backup-catalog-unavailable': 'The list of copies could not be read from the storage.',
  'backup-catalog-timeout': 'The storage did not answer in time.',
  'backup-catalog-unreadable': 'The list of copies in the storage is damaged.',
  'backup-source-unavailable': 'The database is not running yet.',
  'workload-credential-unavailable': 'The credentials of the storage are not in the cluster yet.',
  'backup-resource-ownership-conflict':
    'The cluster has a backup object with the same name, which vPole does not overwrite.',
  'backup-existing-plugin-conflict': 'The database already uses another backup plugin.',
  'restore-name-already-exists': 'A database with this name already exists.',
  'restore-quota-rejected': 'The quota of the tenant is not enough for another database.',
  'restore-storage-too-small': 'The storage is smaller than the data.',
  'restore-recovery-failed':
    'PostgreSQL could not reach the selected state. The changes up to that time may be missing.',
  'restore-resource-deleted': 'The new database was deleted before it was ready.',
}
export const failureText = (code: string) => failures[code] ?? 'The attempt failed.'

/** What the plan of a Git source says about backups, by the codes of the Backups feature. */
export const backupPlanWarnings: Record<string, string> = {
  BackupsStop:
    'vPole makes no more copies of this database. The copies made so far stay and can be restored.',
  BackupCopiesStayAfterMove:
    'New copies go to another storage. The old copies stay in the previous storage, and vPole no longer removes them.',
  BackupWaitsForSchedule:
    'The first copy in the new storage starts at the next scheduled time, and a paused schedule starts none. Use “Back up now” to make one earlier.',
}
