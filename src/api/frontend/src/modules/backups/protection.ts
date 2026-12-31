// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import { isDeleted } from '../../ui/deletion/retention'
import type { PostgresCluster } from '../postgres/types'
import { lastPlannedTime } from '../../data/cronSchedule'
import type { BackupArchive, BackupOperation, BackupPolicy } from './types'

export type ProtectionState =
  | 'setup-failed'
  | 'copy-failed'
  | 'changes-missing'
  | 'first-copy'
  | 'no-copy'
  | 'overdue'
  | 'paused'
  | 'protected'
  | 'stopping'
  | 'stopped'
  | 'deleted'
  | 'unprotected'
  | 'unknown'

/** The one status of a database's backups, in the order of the list: what needs attention comes first. */
export const protectionWords: Record<ProtectionState, { label: string; tone: StatusTone }> = {
  'setup-failed': { label: 'Backups not working', tone: 'danger' },
  'copy-failed': { label: 'Last copy failed', tone: 'danger' },
  'changes-missing': { label: 'Recent changes not saved', tone: 'warning' },
  'no-copy': { label: 'No copy yet', tone: 'danger' },
  overdue: { label: 'No recent copy', tone: 'danger' },
  unprotected: { label: 'Not protected', tone: 'danger' },
  unknown: { label: 'State not known', tone: 'neutral' },
  'first-copy': { label: 'First copy running', tone: 'info' },
  paused: { label: 'Paused', tone: 'neutral' },
  stopping: { label: 'Stopping', tone: 'info' },
  stopped: { label: 'Stopped', tone: 'neutral' },
  deleted: { label: 'Database deleted', tone: 'neutral' },
  protected: { label: 'Protected', tone: 'success' },
}
const order = Object.keys(protectionWords)

/** One database with everything that can bring its data back. */
export interface ProtectedDatabase {
  /** The ID of the database; its policy and all its archives name it. */
  id: string
  name: string
  resourceType: string
  resourceGroupId: string
  /** Null when no database with this ID is left; undefined while that is not known. */
  cluster: PostgresCluster | null | undefined
  policy?: BackupPolicy
  /** Where new copies go. */
  current?: BackupArchive
  /** Copies that stay from an earlier storage or a stopped policy. */
  retired: BackupArchive[]
  /** The newest finished copy of `current` among the operations that were read. */
  lastCopy?: BackupOperation
  runningCopy?: BackupOperation
  state: ProtectionState
}

/** What the lists hold and what the reader may see of them. */
export interface ProtectionFacts {
  policies: readonly BackupPolicy[]
  archives: readonly BackupArchive[]
  /** Null while the databases are not known, so none is called deleted or unprotected. */
  clusters: readonly PostgresCluster[] | null
  /** The newest operations of the tenant, not all of them. Null while they are not known. */
  operations: readonly BackupOperation[] | null
  /** Whether the reader may see the databases, or the backups, of a resource group. */
  seesDatabases: (resourceGroupId: string) => boolean
  seesBackups: (resourceGroupId: string) => boolean
  now: number
}

const isCopy = (operation: BackupOperation) => operation.kind !== 'Restore'
export const isRunning = ({ state }: BackupOperation) => state === 'Pending' || state === 'Running'

/** How long after its planned time a good copy may take to appear. */
const grace = 60 * 60 * 1000

function policyState(
  policy: BackupPolicy,
  lastCopy: BackupOperation | undefined,
  runningCopy: BackupOperation | undefined,
  operationsKnown: boolean,
  now: number,
): ProtectionState {
  if (policy.deleting) return 'stopping'
  if (policy.failureCode) return 'setup-failed'
  const lastSuccess = Date.parse(policy.lastSuccessfulBackupAt ?? '') || 0
  if (lastCopy && lastCopy.state !== 'Succeeded' && Date.parse(lastCopy.createdAt) > lastSuccess)
    return 'copy-failed'
  if (!lastSuccess) return runningCopy ? 'first-copy' : 'no-copy'
  if (policy.walArchivingStatus === 'Failing') return 'changes-missing'
  if (policy.suspended) return 'paused'
  // The failed operation may no longer be among the newest ones, but the policy shows the gap.
  if (!runningCopy && isOverdue(policy, now)) return 'overdue'
  return operationsKnown ? 'protected' : 'unknown'
}

/**
 * Whether the last good copy is older than the schedule allows. The API does not say when the schedule
 * changed, so a time of the present schedule may never have been planned. It surely was when the last
 * good copy followed this schedule. Otherwise that copy came from an earlier schedule or was made by
 * hand, and only the second time without a good copy counts.
 */
function isOverdue({ schedule, lastSuccessfulBackupAt }: BackupPolicy, now: number) {
  const lastSuccess = Date.parse(lastSuccessfulBackupAt ?? '')
  const planned = lastPlannedTime(schedule, now - grace)
  if (planned === undefined || !(lastSuccess < planned)) return false
  const followed = lastPlannedTime(schedule, lastSuccess)
  if (followed !== undefined && lastSuccess - followed <= grace) return true
  const before = lastPlannedTime(schedule, planned - 1)
  return before !== undefined && lastSuccess < before
}

/** Joins policies, archives and databases by the ID of the database. */
export function protectedDatabases({
  policies,
  archives,
  clusters,
  operations,
  seesDatabases,
  seesBackups,
  now,
}: ProtectionFacts): ProtectedDatabase[] {
  const ids = new Set([
    ...policies.map((policy) => policy.resourceId),
    ...archives.map((archive) => archive.resourceId),
    ...(clusters ?? []).map((cluster) => cluster.id),
  ])
  return [...ids]
    .map((id): ProtectedDatabase => {
      const policy = policies.find((item) => item.resourceId === id)
      const own = archives.filter((item) => item.resourceId === id)
      const current = own.find((item) => item.id === policy?.archiveId)
      const retired = own.filter((item) => item !== current)
      const cluster = clusters?.find((item) => item.id === id)
      const resourceGroupId =
        cluster?.resourceGroupId ?? policy?.resourceGroupId ?? own[0].resourceGroupId
      const copies = (operations ?? []).filter(
        (operation) => isCopy(operation) && operation.archiveId === policy?.archiveId,
      )
      const lastCopy = copies.find((operation) => !isRunning(operation))
      const runningCopy = copies.find(isRunning)
      return {
        id,
        name: cluster?.name ?? own[0]?.resourceName ?? id,
        resourceType: policy?.resourceType ?? own[0]?.resourceType ?? 'pole/postgresql',
        resourceGroupId,
        cluster: cluster ?? (clusters && seesDatabases(resourceGroupId) ? null : undefined),
        policy,
        current,
        retired,
        lastCopy,
        runningCopy,
        state: policy
          ? // A deleted database makes no copies until it is restored, so none of them is late or missing.
            cluster && isDeleted(cluster) && !policy.deleting
            ? 'deleted'
            : policyState(policy, lastCopy, runningCopy, operations !== null, now)
          : !seesBackups(resourceGroupId)
            ? 'unknown'
            : retired.length
              ? 'stopped'
              : cluster && isDeleted(cluster)
                ? 'deleted'
                : 'unprotected',
      }
    })
    .sort(
      (a, b) =>
        order.indexOf(a.state) - order.indexOf(b.state) || a.name.localeCompare(b.name, 'en'),
    )
}

/** The databases whose copies a storage keeps, also those that no longer copy to it. */
export const databasesIn = (databases: readonly ProtectedDatabase[], storageId: string) =>
  databases.filter((item) =>
    [item.current, ...item.retired].some((archive) => archive?.destinationId === storageId),
  )
