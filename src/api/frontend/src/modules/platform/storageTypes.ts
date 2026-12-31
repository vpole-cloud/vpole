// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PoleResourceType } from '../../types'

export interface PlatformDeploymentTarget {
  id: string
  technicalName: string
  displayName: string
  enabled: boolean
  acceptsWorkloads: boolean
  isDefault: boolean
  connection: { kind: string; version: number }
  deletionRequestedAtUtc: string | null
  networkPolicy: {
    readiness: 'EnforcementRequired' | 'EnforcementAttested' | 'IsolationNotEnforced'
    /** Other values than this one need no words of their own yet. */
    reason: 'WriterPermissionsMissing' | (string & {})
  }
}

export type StorageMediaType = 'Unknown' | 'HDD' | 'SSD' | 'NVMe' | 'Network'
export type StoragePerformanceTier = 'Standard' | 'Bulk' | 'Fast' | 'Ultra'
export type StorageProfileTenantAccessMode = 'AllTenants' | 'SelectedTenants'
export interface StorageProfileTenantAccess {
  mode: StorageProfileTenantAccessMode
  tenantIds: string[]
}

export interface StorageProfileSizeLimits {
  minSizeGb?: number | null
  maxSizeGb?: number | null
}

export interface ResolvedStorageProfile {
  profileId: string
  displayName: string
  storageClassName: string
  mediaType: StorageMediaType
  performanceTier: StoragePerformanceTier
}

export interface StorageProfile {
  technicalName: string
  id: string
  displayName: string
  description: string
  mediaType: StorageMediaType
  performanceTier: StoragePerformanceTier
  isEnabled: boolean
  isDefault: boolean
  targetMappings: Array<{ deploymentTargetId: string; storageClassName: string }>
  revision: number
  allowedResourceTypes: PoleResourceType[]
  tenantAccess: StorageProfileTenantAccess
  sizeLimits?: StorageProfileSizeLimits | null
}

/** A profile offered to the active tenant for one deployment target. */
export type AvailableStorageProfile = Omit<
  StorageProfile,
  'isEnabled' | 'targetMappings' | 'tenantAccess'
>

/** The policy that can change after creation. An existing target mapping can only be kept or removed. */
export interface StorageProfilePolicyInput {
  displayName: string
  description: string
  isEnabled: boolean
  isDefault: boolean
  targetMappings: Array<{ deploymentTargetId: string; storageClassName: string }>
  allowedResourceTypes: PoleResourceType[]
  tenantAccess: StorageProfileTenantAccess
  sizeLimits: StorageProfileSizeLimits | null
}

/** Adds the values that are fixed at creation. */
export interface CreateStorageProfileInput extends StorageProfilePolicyInput {
  technicalName: string
  mediaType: StorageMediaType
  performanceTier: StoragePerformanceTier
}

/** The server rejects an update that names a value fixed at creation. */
export interface UpdateStorageProfileInput extends StorageProfilePolicyInput {
  revision: number
}

export interface KubernetesStorageClass {
  name: string
  provisioner: string
  isDefault: boolean
  reclaimPolicy?: string | null
  volumeBindingMode?: string | null
  allowVolumeExpansion?: boolean | null
}

export interface KubernetesStorageOwner {
  tenantId?: string | null
  resourceGroupId?: string | null
  resourceType?: string | null
  resourceId?: string | null
  resourceName?: string | null
}

export interface KubernetesPersistentVolume {
  name: string
  capacity?: string | null
  status?: string | null
  storageClassName?: string | null
  boundClaimNamespace?: string | null
  boundClaimName?: string | null
  reclaimPolicy?: string | null
  owner: KubernetesStorageOwner
}

export interface KubernetesPersistentVolumeClaim {
  name: string
  namespace: string
  capacity?: string | null
  requestedCapacity?: string | null
  status?: string | null
  storageClassName?: string | null
  volumeName?: string | null
  owner: KubernetesStorageOwner
}

export interface StorageObservation {
  deploymentTargetId: string
  connectionVersion: number
  observationVersion: number | null
  checkedAtUtc: string
  complete: boolean
  storageClasses: KubernetesStorageClass[]
  persistentVolumes: KubernetesPersistentVolume[]
  persistentVolumeClaims: KubernetesPersistentVolumeClaim[]
}
