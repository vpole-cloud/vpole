// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'
import type { ResourcePlacement } from '../../types'

export type PostgresReplicationMode = 'Asynchronous' | 'SynchronousHa'

export interface PostgresCluster {
  id: string
  name: string
  resourceGroupId: string
  revision: number
  lifecycle: 'Prepared' | 'Active' | 'Deleting' | 'Purging'
  /** The server says both dates of a deleted database. */
  deletionRequestedAtUtc?: string | null
  deletionDeadlineUtc?: string | null
  spec: {
    instances: number
    storage: number
    storageProfileId: string
    version: number
    replicationMode: PostgresReplicationMode
  }
  placement: ResourcePlacement
  gitOps?: GitOpsStatus | null
}

/** The administrator of a database. These values stay in the component that shows them. */
export interface PostgresCredentialValues {
  username: string
  password: string
  connectionString: string
}

export interface PostgresCapabilities {
  from: number
  to: number
}

/** The shape of a `PostgresCluster` declaration: a reference is the name of a resource. */
export interface PostgresInput {
  name: string
  resourceGroup: string
  version: number
  instances: number
  replicationMode: PostgresReplicationMode
  placement: { isolationScope?: string; computeProfile?: string }
  storage: { sizeGb: number; profile: string }
  password: string
}

export interface PostgresUpdateInput {
  instances?: number
  replicationMode?: PostgresReplicationMode
  /** The technical name of a compute profile. */
  placement?: { computeProfile: string }
  storage?: { sizeGb: number }
}

export interface PostgresManagedDatabaseCandidate {
  id: string
  name: string
  resourceGroupId: string
  isolationScopeId: string
  instances: number
  replicationMode: PostgresReplicationMode
}

/** What the refused deletion of a database says about the resources that keep data in it. */
export interface ManagedDatabaseOwners {
  /** Those that the reader may see. */
  resources: { resourceType: string; resourceId: string; name: string }[]
  hiddenResourceCount: number
}
