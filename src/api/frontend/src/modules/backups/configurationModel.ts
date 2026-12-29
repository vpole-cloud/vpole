// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { BackupPolicy, BackupPolicyDraft, SavedBackup } from './types'

/** A policy or a storage as the reader saw it. Its name is the address of a change. */
export interface BackupConfigurationVersion {
  id: string
  name: string
  revision: number
}

export interface BackupPolicyConfiguration {
  baseline: BackupPolicyDraft
  version: BackupConfigurationVersion | undefined
  draft: BackupPolicyDraft
}

function policyInput(current?: BackupPolicy): BackupPolicyDraft {
  return {
    name: current?.name ?? '',
    resourceType: current?.resourceType ?? 'pole/postgresql',
    resourceId: current?.resourceId ?? '',
    destinationId: current?.destinationId ?? '',
    schedule: current?.schedule ?? '0 2 * * *',
    suspended: current?.suspended ?? false,
    retentionDays: current?.retentionDays ?? 30,
  }
}

export function backupPolicyConfiguration(current?: BackupPolicy): BackupPolicyConfiguration {
  const baseline = policyInput(current)
  return {
    baseline,
    version: current && { id: current.id, name: current.name, revision: current.revision },
    draft: { ...baseline },
  }
}

/** The draft was accepted: it is the configuration now, in a new revision. */
export function savedBackupPolicyConfiguration(
  { draft }: BackupPolicyConfiguration,
  { id, revision }: SavedBackup,
): BackupPolicyConfiguration {
  return { baseline: draft, version: { id, name: draft.name, revision }, draft: { ...draft } }
}

function policyChanges({ baseline, draft }: BackupPolicyConfiguration): Partial<BackupPolicyDraft> {
  return Object.fromEntries(
    Object.entries(draft).filter(
      ([key, value]) => value !== baseline[key as keyof BackupPolicyDraft],
    ),
  )
}

export function isBackupPolicyDirty(state: BackupPolicyConfiguration): boolean {
  return Object.keys(policyChanges(state)).length > 0
}

export function reapplyBackupPolicyChanges(
  state: BackupPolicyConfiguration,
  current: BackupPolicy,
): BackupPolicyConfiguration {
  const latest = backupPolicyConfiguration(current)
  return { ...latest, draft: { ...latest.draft, ...policyChanges(state) } }
}
