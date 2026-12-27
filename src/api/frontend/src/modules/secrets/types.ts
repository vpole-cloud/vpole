// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'
export interface SecretMetadata {
  gitOps?: GitOpsStatus | null
  id: string
  tenantId: string
  resourceGroupId: string
  isolationScopeId: string
  name: string
  purpose: string
  keyNames: string[]
  missingValueKeys?: string[]
  currentVersion: number
  revision: number
  lifecycle: string
  createdAtUtc: string
  updatedAtUtc: string
  managedBy?: {
    resourceType: string
    resourceId: string
    bindingId: string
    purpose: string
    sharingPolicy: 'Shareable' | 'OwnerOnly'
  } | null
}

export interface SecretInput {
  resourceGroupId: string
  isolationScopeId: string
  name: string
  purpose: string
  values: Record<string, string>
}

/** What a change of a secret answers. */
export interface SavedSecret {
  id: string
  revision: number
}

export interface SecretBindingInput {
  name: string
  consumer: { kind: string; name: string }
  keyMappings: Record<string, string>
}

export interface SecretUsage {
  binding: {
    id: string
    /** The ID when nobody named the binding. */
    name: string
    consumerType: string
    consumerId: string
    keyMappings: Record<string, string>
    usage: 'Runtime' | 'Bootstrap' | 'BackupStorage' | 'TelemetryExport'
    gitOps?: GitOpsStatus | null
  }
  affectedDeploymentIds: string[]
}

/** A Secret that one resource may use, with the state of its copies for that resource. */
export interface ConsumerSecretBinding {
  secret: SecretMetadata
  binding: SecretUsage['binding']
  projections: SecretProjection[]
}

export interface SecretProjection {
  resourceDeploymentId: string
  bindingId: string
  desiredVersion: number
  appliedVersion: number | null
  health: 'Pending' | 'Ready' | 'Failed' | 'Deleted'
  lastAttemptAtUtc: string | null
  failureCode: string | null
}
