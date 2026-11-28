// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'
import type { ResourcePlacement } from '../../types'

export type SeaweedFSLifecycle = 'Prepared' | 'Active' | 'Deleting' | 'Purging' | 'Deleted'

export const seaweedFSType = 'pole/seaweedfs'
export type SeaweedFSMode = 'SingleNode' | 'Replicated'
export interface SeaweedFSSpec {
  existingPostgresId?: string | null
  mode: SeaweedFSMode
  storage: { sizeGb: number; storageProfileId: string }
}
export interface SeaweedFSInput {
  name: string
  resourceGroupId: string
  spec: SeaweedFSSpec
  tags: string[]
  computeProfileId?: string
  placement: { isolationScopeId: string; deploymentTargetId: string }
}
export interface SeaweedFSInstance {
  id: string
  name: string
  resourceGroupId: string
  spec: SeaweedFSSpec
  tags: string[]
  placement: ResourcePlacement | null
  revision: number
  lifecycle: SeaweedFSLifecycle
  deletionDeadlineUtc: string | null
  gitOps?: GitOpsStatus | null
}
export interface SeaweedFSBucket {
  id: string
  name: string
  revision: number
  lifecycle: SeaweedFSLifecycle
  deletionDeadlineUtc: string | null
  secretId: string
}
