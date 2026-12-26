// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchAvailableComputeProfiles } from '../../api'
import { usableStatus } from '../../data/hasHealthyCurrentQueryData'
import { eligibilityKeys } from '../../data/queryKeys'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { groupInterests } from '../../realtime/resourceInterests'
import type { AvailableComputeProfile, LoadStatus } from '../../types'

export interface ComputeProfileChoices {
  items: AvailableComputeProfile[]
  status: LoadStatus
  retry: () => void
}

/** The compute profiles that a web service of this group can use now. */
export function useWebServiceEligibility(
  api: { baseUrl: string; tenantId?: string; token?: string },
  active: boolean,
  resourceGroupId?: string,
): ComputeProfileChoices {
  const origin = useApiScope(api)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: eligibilityKeys.compute('pole/web-service'),
    enabled: Boolean(api.tenantId),
    active,
    realtime: [
      ...groupInterests(api.tenantId, resourceGroupId),
      { topic: 'compute-eligibility', tenantId: api.tenantId },
    ],
    resourceGroupId,
    load: (signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        'pole/web-service',
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  return {
    items: query.resource ?? [],
    status: usableStatus(query),
    retry: () => void query.refresh(),
  }
}
