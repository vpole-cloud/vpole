// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import type { PostgresCluster } from '../postgres/types'
import type { BackupArchive, BackupOperation, BackupPolicy } from './types'

export type ProtectionState =
  | 'setup-failed'
  | 'copy-failed'
  | 'changes-missing'
  | 'first-copy'
  | 'no-copy'
  | 'paused'
  | 'protected'
  | 'stopping'
  | 'stopped'
  | 'unprotected'

/** The one status of a database's backups, in the order of the list: what needs attention comes first. */
export const protectionWords: Record<ProtectionState, { label: string; tone: StatusTone }> = {
  'setup-failed': { label: 'Backups not working', tone: 'danger' },
  'copy-failed': { label: 'Last copy failed', tone: 'danger' },
  'changes-missing': { label: 'Recent changes not saved', tone: 'warning' },
  'no-copy': { label: 'No copy yet', tone: 'danger' },
  unprotected: { label: 'Not protected', tone: 'danger' },
  'first-copy': { label: 'First copy running', tone: 'info' },
  paused: { label: 'Paused', tone: 'neutral' },
  stopping: { label: 'Stopping', tone: 'info' },
  stopped: { label: 'Stopped', tone: 'neutral' },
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

const isCopy = (operation: BackupOperation) => operation.kind !== 'Restore'
export const isRunning = ({ state }: BackupOperation) => state === 'Pending' || state === 'Running'

function stateOf(
  policy: BackupPolicy | undefined,
  retired: BackupArchive[],
  lastCopy: BackupOperation | undefined,
  runningCopy: BackupOperation | undefined,
): ProtectionState {
  if (!policy) return retired.length ? 'stopped' : 'unprotected'
  if (policy.deleting) return 'stopping'
  if (policy.failureCode) return 'setup-failed'
  const lastSuccess = Date.parse(policy.lastSuccessfulBackupAt ?? '') || 0
  if (lastCopy && lastCopy.state !== 'Succeeded' && Date.parse(lastCopy.createdAt) > lastSuccess)
    return 'copy-failed'
  if (!lastSuccess) return runningCopy ? 'first-copy' : 'no-copy'
  if (policy.walArchivingStatus === 'Failing') return 'changes-missing'
  return policy.suspended ? 'paused' : 'protected'
}

/** Joins policies, archives and databases by the ID of the database. */
export function protectedDatabases({
  policies,
  archives,
  clusters,
  operations,
}: {
  policies: readonly BackupPolicy[]
  archives: readonly BackupArchive[]
  /** Null while the databases are not known, so none is called deleted or unprotected. */
  clusters: readonly PostgresCluster[] | null
  operations: readonly BackupOperation[]
}): ProtectedDatabase[] {
  const ids = new Set([
    ...policies.map((policy) => policy.resourceId),
    ...archives.map((archive) => archive.resourceId),
    ...(clusters ?? []).map((cluster) => cluster.id),
  ])
  return [...ids]
    .map((id) => {
      const policy = policies.find((item) => item.resourceId === id)
      const own = archives.filter((item) => item.resourceId === id)
      const current = own.find((item) => item.id === policy?.archiveId)
      const retired = own.filter((item) => item !== current)
      const cluster = clusters && (clusters.find((item) => item.id === id) ?? null)
      const copies = operations.filter(
        (operation) => isCopy(operation) && operation.archiveId === policy?.archiveId,
      )
      const lastCopy = copies.find((operation) => !isRunning(operation))
      const runningCopy = copies.find(isRunning)
      return {
        id,
        name: cluster?.name ?? own[0]?.resourceName ?? id,
        resourceType: policy?.resourceType ?? own[0]?.resourceType ?? 'pole/postgresql',
        resourceGroupId:
          cluster?.resourceGroupId ?? policy?.resourceGroupId ?? own[0].resourceGroupId,
        cluster: clusters ? cluster : undefined,
        policy,
        current,
        retired,
        lastCopy,
        runningCopy,
        state: stateOf(policy, retired, lastCopy, runningCopy),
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
