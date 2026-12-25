// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchAvailableComputeProfiles, fetchAvailableStorageProfiles } from '../../api'
import { eligibilityKeys } from '../../data/queryKeys'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import {
  computeProfileLabel,
  restoreProfileChoice,
  storageProfileLabel,
} from './restoreProfileModel'
import type { BackupArchive } from './types'

export interface RestoreProfileSelection {
  computeProfileId: string
  storageProfileId: string
}

/** The profiles a tenant can select now for a resource restored from `archive`. */
export function useRestoreProfiles(
  archive: BackupArchive | undefined,
  selection: RestoreProfileSelection,
) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const scope = [api.baseUrl, api.tenantId]
  const resourceType = archive?.resourceType ?? ''
  const targetId = archive?.deploymentTargetId ?? ''
  const compute = useScopedQuery({
    scope,
    key: eligibilityKeys.compute(resourceType, targetId),
    enabled: Boolean(archive),
    realtime: [{ topic: 'compute-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        targetId,
        origin.credential(),
        api.tenantId,
        signal,
        resourceType,
      ),
  })
  const storage = useScopedQuery({
    scope,
    key: eligibilityKeys.storage(resourceType, targetId),
    enabled: Boolean(archive),
    realtime: [{ topic: 'storage-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableStorageProfiles(
        api.baseUrl,
        resourceType,
        targetId,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  return {
    compute: restoreProfileChoice(
      archive && {
        id: archive.computeProfile.id,
        label: computeProfileLabel(archive.computeProfile),
      },
      compute.resource?.map((item) => ({
        id: item.id,
        label: computeProfileLabel({ name: item.displayName, ...item.resources.requests }),
      })) ?? null,
      compute.failure,
      selection.computeProfileId,
    ),
    storage: restoreProfileChoice(
      archive && {
        id: archive.storageProfile.id,
        label: storageProfileLabel(archive.storageProfile),
      },
      storage.resource?.map((item) => ({
        id: item.id,
        label: storageProfileLabel({ ...item, name: item.displayName }),
      })) ?? null,
      storage.failure,
      selection.storageProfileId,
    ),
  }
}
