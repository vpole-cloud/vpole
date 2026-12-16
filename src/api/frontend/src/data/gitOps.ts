// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const gitOpsSourceResourceType = 'pole/gitops-source'

export interface GitOpsStatus {
  sourceId: string
  sourceUrl: string
  blocker: string | null
  pendingRemoval: boolean
  configurationApplied: boolean
}

/** A permitted writer may edit desired configuration only when no Git source owns it. */
export function canEditDesiredConfiguration(canWrite: boolean, status?: GitOpsStatus | null) {
  return canWrite && !status
}
