// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  StorageProfile,
  StorageProfilePolicyInput,
  CreateStorageProfileInput,
  UpdateStorageProfileInput,
  StorageMediaType,
  StoragePerformanceTier,
  StorageProfileTenantAccessMode,
} from './storageTypes'
import type { PoleResourceType } from '../../types'
export interface StorageDraft {
  technicalName: string
  displayName: string
  description: string
  mediaType: StorageMediaType
  performanceTier: StoragePerformanceTier
  isEnabled: boolean
  isDefault: boolean
  /** The class for the selected target; empty when the profile does not use that target. */
  storageClassName: string
  allowedResourceTypes: PoleResourceType[]
  tenantAccessMode: StorageProfileTenantAccessMode
  tenantIdsText: string
  minSizeGb: string
  maxSizeGb: string
}
type TargetMappings = StorageProfile['targetMappings']

const invalidTechnicalName = (name: string) =>
  !/^[a-z](?:[a-z0-9-]*[a-z0-9])?$/.test(name) || name.length > 63

/** Shapes a new profile. `copied` are the mappings of the profile it is a copy of. */
export function createStorageProfileCommand(
  draft: StorageDraft,
  copied: TargetMappings,
  deploymentTargetId: string,
): { input: CreateStorageProfileInput } | { error: string } {
  if (invalidTechnicalName(draft.technicalName))
    return {
      error:
        'Technical name must be a lowercase DNS label starting with a letter (maximum 63 characters).',
    }
  const policy = storageProfilePolicy(draft, copied, deploymentTargetId)
  if ('error' in policy) return policy
  return {
    input: {
      technicalName: draft.technicalName,
      mediaType: draft.mediaType,
      performanceTier: draft.performanceTier,
      ...policy.input,
    },
  }
}

/** Shapes an update. It leaves out every value fixed at creation and never changes an existing mapping. */
export function updateStorageProfileCommand(
  draft: StorageDraft,
  baseline: StorageProfile,
  deploymentTargetId: string,
): { input: UpdateStorageProfileInput } | { error: string } {
  const existing = baseline.targetMappings.find(
    (mapping) => mapping.deploymentTargetId === deploymentTargetId,
  )
  const storageClassName =
    existing && draft.storageClassName ? existing.storageClassName : draft.storageClassName
  const policy = storageProfilePolicy(
    { ...draft, storageClassName },
    baseline.targetMappings,
    deploymentTargetId,
  )
  if ('error' in policy) return policy
  return { input: { ...policy.input, revision: baseline.revision } }
}

function storageProfilePolicy(
  draft: StorageDraft,
  current: TargetMappings,
  deploymentTargetId: string,
): { input: StorageProfilePolicyInput } | { error: string } {
  const tenantIds = draft.tenantIdsText
    .split(',')
    .map((item) => item.trim())
    .filter(Boolean)
  const minSize = draft.minSizeGb.trim() ? Number(draft.minSizeGb) : null
  const maxSize = draft.maxSizeGb.trim() ? Number(draft.maxSizeGb) : null
  if (!draft.displayName.trim()) return { error: 'Display name is required.' }
  const storageClassName = draft.storageClassName.trim()
  const isSelected = (mapping: { deploymentTargetId: string }) =>
    mapping.deploymentTargetId === deploymentTargetId
  const selected = storageClassName ? [{ deploymentTargetId, storageClassName }] : []
  const targetMappings = current.some(isSelected)
    ? current.flatMap((mapping) => (isSelected(mapping) ? selected : [{ ...mapping }]))
    : [...current.map((mapping) => ({ ...mapping })), ...selected]
  if (!targetMappings.length)
    return { error: 'A profile needs a storage class on at least one deployment target.' }
  if (!draft.allowedResourceTypes.length)
    return { error: 'At least one resource type is required.' }
  if (draft.tenantAccessMode === 'SelectedTenants' && !tenantIds.length)
    return { error: 'At least one tenant id is required for selected tenants.' }
  if (
    [minSize, maxSize].some((size) => size !== null && (!Number.isSafeInteger(size) || size <= 0))
  )
    return { error: 'Size limits must be positive whole numbers.' }
  if (minSize !== null && maxSize !== null && minSize > maxSize)
    return { error: 'Minimum size must be less than or equal to maximum size.' }
  return {
    input: {
      displayName: draft.displayName.trim(),
      description: draft.description.trim(),
      isEnabled: draft.isEnabled,
      isDefault: draft.isDefault,
      targetMappings,
      allowedResourceTypes: [...draft.allowedResourceTypes],
      tenantAccess: {
        mode: draft.tenantAccessMode,
        tenantIds: draft.tenantAccessMode === 'SelectedTenants' ? tenantIds : [],
      },
      sizeLimits:
        minSize !== null || maxSize !== null ? { minSizeGb: minSize, maxSizeGb: maxSize } : null,
    },
  }
}
