// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'

export interface ResourceConnection {
  id: string
  name: string
  sourceResourceType: string
  sourceResourceId: string
  /** The source's group, stored when the connection was created. */
  sourceResourceGroupId: string
  destinationResourceType: string
  destinationResourceId: string
  /** The destination's group, stored when the connection was created. */
  destinationResourceGroupId: string
  endpointId: string
  status: string
  gitOps?: GitOpsStatus | null
  generation: number
  targets: {
    targetId: string
    phase: 'Apply' | 'Cleanup'
    status: string
    host: string
    port: number
    failureCode: string | null
  }[]
}
