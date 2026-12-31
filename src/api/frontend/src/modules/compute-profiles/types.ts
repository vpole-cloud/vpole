// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AvailableComputeProfile } from '../../api/types'

/** One cluster that offers the profile, with the rules that choose its nodes. The console only sends it back. */
export type ComputeProfileMapping = {
  deploymentTargetId: string
  nodeSelector: readonly unknown[]
  requiredNodeAffinity: readonly unknown[]
  preferredNodeAffinity: readonly unknown[]
  tolerations: readonly unknown[]
  runtimeClassName: string | null
}

/** What can change after creation. */
export interface ComputeProfilePolicy {
  displayName: string
  description: string
  allowedResourceTypes: string[]
  tenantAccess: { kind: string; tenantIds: string[] }
  targetMappings: ComputeProfileMapping[]
  isEnabled: boolean
  isDefault: boolean
}

/** What is fixed at creation. The server refuses an update that names one of these values. */
export type ComputeProfileSize = Pick<
  AvailableComputeProfile,
  'technicalName' | 'resources' | 'architecture' | 'extendedResources'
>

export type CreateComputeProfileInput = ComputeProfilePolicy & ComputeProfileSize
export type UpdateComputeProfileInput = ComputeProfilePolicy & { revision: number }

export type ComputeProfile = ComputeProfilePolicy &
  ComputeProfileSize & {
    id: string
    revision: number
    createdAtUtc: string
    updatedAtUtc: string
  }

/** Counts over all tenants, without a name of a resource or a tenant. */
export interface ComputeProfileUsage {
  resources: number
  tenants: number
  /** Those of the resources that a user deleted and vPole still keeps. */
  deletedResources: number
}
