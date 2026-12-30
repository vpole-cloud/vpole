// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'
import type { ResourcePlacement } from '../../types'

export interface RedisService {
  id: string
  name: string
  resourceGroupId: string
  spec: { storage: { sizeGb: number; storageProfileId: string } }
  tags: string[]
  revision: number
  lifecycle: 'Prepared' | 'Active' | 'Deleting' | 'Purging'
  /** A deleted service has both. It can be restored until the deadline. */
  deletionRequestedAtUtc?: string | null
  deletionDeadlineUtc?: string | null
  gitOps?: GitOpsStatus | null
  placement: ResourcePlacement | null
}

/** A new service. It refers to its group, placement and profiles by name, like a declaration. */
export interface RedisInput {
  name: string
  resourceGroup: string
  placement: { isolationScope?: string; computeProfile?: string }
  storage: { sizeGb: number; profile: string }
  tags: string[]
}

/** What can change after creation. Without a compute profile the service keeps the current one. */
export interface RedisUpdateInput {
  tags: string[]
  placement?: { computeProfile: string }
}
