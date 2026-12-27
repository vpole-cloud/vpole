// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { fetchWebServiceChange } from './changesApi'
import type { WebServiceChange } from './changeTypes'

/** The change of an earlier release, from the changes that the page has already or from its own read. */
export function useRelease(
  serviceId: string,
  releaseId: string,
  known: readonly WebServiceChange[],
) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const listed = known.find(({ release }) => release?.id === releaseId)
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['web-services', 'change', serviceId, releaseId],
    enabled: !listed,
    // The number, the commit and the image of a release never change.
    freshFor: Infinity,
    load: (signal) =>
      fetchWebServiceChange(api.baseUrl, serviceId, releaseId, credential(), api.tenantId, signal),
  })
  return {
    change: listed ?? read.resource?.change ?? null,
    failure: listed ? '' : read.failure,
  }
}
