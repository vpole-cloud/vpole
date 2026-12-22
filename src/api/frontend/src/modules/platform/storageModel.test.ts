// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import {
  createStorageProfileCommand,
  updateStorageProfileCommand,
  type StorageDraft,
} from './storageModel'
import type { StorageProfile } from './storageTypes'
const draft: StorageDraft = {
  technicalName: 'data-disk',
  displayName: ' Data disk ',
  description: '',
  mediaType: 'SSD',
  performanceTier: 'Standard',
  isEnabled: true,
  isDefault: false,
  storageClassName: 'updated',
  allowedResourceTypes: ['pole/redis'],
  tenantAccessMode: 'AllTenants',
  tenantIdsText: 'old-tenant',
  minSizeGb: '',
  maxSizeGb: '',
}
const baseline = {
  technicalName: 'data-disk',
  mediaType: 'NVMe',
  performanceTier: 'Ultra',
  revision: 7,
  targetMappings: [
    { deploymentTargetId: 'a', storageClassName: 'original' },
    { deploymentTargetId: 'b', storageClassName: 'retained' },
  ],
} as StorageProfile

it('updates only the policy: fixed values are left out and existing mappings stay as they are', () => {
  const command = updateStorageProfileCommand(draft, baseline, 'a')
  expect(command).toEqual({
    input: {
      revision: 7,
      displayName: 'Data disk',
      description: '',
      isEnabled: true,
      isDefault: false,
      targetMappings: [
        { deploymentTargetId: 'a', storageClassName: 'original' },
        { deploymentTargetId: 'b', storageClassName: 'retained' },
      ],
      allowedResourceTypes: ['pole/redis'],
      tenantAccess: { mode: 'AllTenants', tenantIds: [] },
      sizeLimits: null,
    },
  })
})
it('adds a target that the profile does not use yet, and only when a class is chosen', () => {
  expect(updateStorageProfileCommand(draft, baseline, 'c')).toMatchObject({
    input: {
      targetMappings: [
        ...baseline.targetMappings,
        { deploymentTargetId: 'c', storageClassName: 'updated' },
      ],
    },
  })
  expect(
    updateStorageProfileCommand({ ...draft, storageClassName: '' }, baseline, 'c'),
  ).toMatchObject({ input: { targetMappings: baseline.targetMappings } })
})
it('removes a target but keeps at least one', () => {
  const removed = { ...draft, storageClassName: '' }
  expect(updateStorageProfileCommand(removed, baseline, 'a')).toMatchObject({
    input: { targetMappings: [{ deploymentTargetId: 'b', storageClassName: 'retained' }] },
  })
  const single = { ...baseline, targetMappings: baseline.targetMappings.slice(0, 1) }
  expect(updateStorageProfileCommand(removed, single, 'a')).toEqual({
    error: 'A profile needs a storage class on at least one deployment target.',
  })
})
it('creates a copy with its own fixed values and the other mappings of its source', () => {
  expect(createStorageProfileCommand(draft, baseline.targetMappings, 'a')).toMatchObject({
    input: {
      technicalName: 'data-disk',
      mediaType: 'SSD',
      performanceTier: 'Standard',
      targetMappings: [
        { deploymentTargetId: 'a', storageClassName: 'updated' },
        { deploymentTargetId: 'b', storageClassName: 'retained' },
      ],
    },
  })
})
it.each(['NaN', '0', '-1', '1.5'])(
  'rejects invalid capacity %s before JSON can silently change it',
  (minSizeGb) => {
    expect(createStorageProfileCommand({ ...draft, minSizeGb }, [], 'a')).toEqual({
      error: 'Size limits must be positive whole numbers.',
    })
  },
)

it.each(['Uppercase', '1disk', 'bad_name', '', 'a'.repeat(64)])(
  'rejects invalid technical name %s',
  (technicalName) => {
    expect(createStorageProfileCommand({ ...draft, technicalName }, [], 'a')).toHaveProperty(
      'error',
    )
  },
)
