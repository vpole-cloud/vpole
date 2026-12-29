// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'

/** A new storage. Everything it uses is given by its name. */
export interface BackupDestinationInput {
  name: string
  resourceGroup: string
  isolationScope: string
  endpoint: string
  bucket: string
  prefix: string
  credentials: { secret: string; accessKeyIdKey: string; secretAccessKeyKey: string }
}

export interface BackupDestination {
  gitOps?: GitOpsStatus | null
  id: string
  name: string
  resourceGroupId: string
  isolationScopeId: string
  endpoint: string
  bucket: string
  prefix: string
  credentialSecretId: string
  accessKeyIdKey: string
  secretAccessKeyKey: string
  revision: number
}

/** The settings that a form edits, with the IDs that the lists use. */
export interface BackupPolicyDraft {
  name: string
  resourceType: string
  resourceId: string
  destinationId: string
  schedule: string
  suspended: boolean
  retentionDays: number
}

/** Everything of a policy that can change. The storage is given by its name. */
export interface BackupPolicyChange {
  destination: string
  schedule: string
  retentionDays: number
  suspended: boolean
}

/** A new policy. The database and the storage are given by their names. */
export interface BackupPolicyInput extends BackupPolicyChange {
  name: string
  service: { kind: 'PostgresCluster'; name: string }
}

/** What a creation or a change of a storage or a policy answers. */
export interface SavedBackup {
  id: string
  revision: number
}

export interface BackupPolicy extends BackupPolicyDraft {
  gitOps?: GitOpsStatus | null
  id: string
  /** The source's group, which authorizes every action on the policy. */
  resourceGroupId: string
  archiveId: string
  revision: number
  appliedRevision: number
  deleting: boolean
  nextScheduledAt?: string | null
  failureCode?: string | null
  lastSuccessfulBackupAt?: string | null
  walArchivingStatus?: string | null
}

/** The source's compute profile with its requested CPU and memory, as it was when the archive was created. */
export interface ArchiveComputeProfile {
  id: string
  name: string
  cpuMillis: number
  memoryMi: number
}

/** The source's storage profile, as it was when the archive was created. */
export interface ArchiveStorageProfile {
  id: string
  name: string
  mediaType: string
  performanceTier: string
}

export interface BackupArchive {
  id: string
  /** The source's group when the archive was created, which authorizes its catalog, restores and forgetting. */
  resourceGroupId: string
  resourceType: string
  resourceId: string
  resourceName: string
  destinationId: string
  serverName: string
  active: boolean
  createdAt: string
  supportsPointInTimeRecovery: boolean
  storageGiB: number
  computeProfile: ArchiveComputeProfile
  storageProfile: ArchiveStorageProfile
}

export interface BackupCatalogEntry {
  backupId: string
  completedAt: string
}

export interface BackupOperation {
  id: string
  resourceGroupId: string
  policyId: string
  archiveId: string
  kind: 'Backup' | 'Restore' | 'ScheduledBackup'
  state: 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Interrupted'
  createdAt: string
  updatedAt: string
  failureCode?: string | null
  newResourceId?: string | null
  backupId?: string | null
  targetTime?: string | null
}

export interface BackupOperationPage {
  items: BackupOperation[]
  nextCursor: string | null
}

export type BackupRestoreSelection =
  { backupId: string; targetTime?: never } | { targetTime: string; backupId?: never }

export type BackupRestoreInput = BackupRestoreSelection & {
  idempotencyKey: string
  name: string
  confirmed: boolean
  storageGiB?: number
  /** Without a profile, the restored resource gets the archive's original one. */
  computeProfileId?: string
  storageProfileId?: string
}
