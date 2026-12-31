// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'
import type { ConnectionSuspension } from '../../data/resourceDeletion'
export interface ResourceGroup {
  gitOps?: GitOpsStatus | null
  id: string
  name: string
  description: string
  resourceCount: number
  tags: string[]
}

export interface IsolationScope {
  gitOps?: GitOpsStatus | null
  id: string
  resourceGroupId: string
  name: string
  isDefault: boolean
  lifecycle: 'active' | 'deleting'
  revision: number
  createdAtUtc: string
  updatedAtUtc: string
}

export interface ResourceGroupInput {
  name: string
  description: string
  tags: string[]
}

/** The network namespace of an isolation scope in the cluster. */
export interface RuntimeCell {
  id: string
  isolationScopeId: string
  kubernetesNamespace: string
  state: 'provisioning' | 'ready' | 'failed' | 'deleting' | 'deleted'
  failureCode: string | null
  retryNotBeforeUtc: string | null
}

export interface ConnectedResource {
  resourceType: string
  resourceId: string
  name: string | null
  resourceGroupId: string
}

export interface GroupConnectionDto {
  id: string
  name: string
  source: ConnectedResource
  destination: ConnectedResource
  status: 'Pending' | 'Applied' | 'Failed' | 'Suspended' | 'Deleting'
  failureCode: string | null
  suspension: ConnectionSuspension | null
}
