// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchResourceGroupResources, fetchSecretProjections, fetchSecretUsage } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useAppServices } from '../../shell/AppContext'
import type { ResourceRegistration, SecretMetadata } from '../../types'
import { keepFailures, secretUsers } from './delivery'
import { useSecretQuery } from './queries'
import { secretInterests } from './realtime'
import type { SecretProjection } from './types'

/** Who may read the Secret and what reached their clusters. */
export function useSecretDeliveries(secret: SecretMetadata) {
  const { api } = useAppServices()
  const { id, resourceGroupId, currentVersion } = secret
  const usage = useSecretQuery(
    ['secrets', 'usage', id],
    (token, signal) => fetchSecretUsage(api.baseUrl, id, token, api.tenantId, signal),
    { interval: 60000, resourceGroupId },
  )
  const projections = useSecretQuery(
    ['secrets', 'projections', id],
    (token, signal) => fetchSecretProjections(api.baseUrl, id, token, api.tenantId, signal),
    { interval: 60000, resourceGroupId },
  )
  // Lives as long as the page, never longer; see `keepFailures`.
  const [seen, setSeen] = useState<{
    answer: SecretProjection[] | null
    items: SecretProjection[]
  }>({ answer: null, items: [] })
  if (projections.resource !== seen.answer)
    setSeen({
      answer: projections.resource,
      items: keepFailures(seen.items, projections.resource ?? []),
    })
  const known =
    usage.resource && projections.resource
      ? secretUsers(usage.resource, seen.items, currentVersion)
      : null
  const refresh = async () => {
    await Promise.all([usage.refresh(), projections.refresh()])
  }
  const unsettled = Boolean(
    known &&
    (known.leftovers.length ||
      known.users.some((user) => user.state && user.state !== 'delivered')),
  )
  useVisibleRefresh(
    unsettled,
    projections.refresh,
    2500,
    secretInterests(api.tenantId, ['secrets', 'projections', id]),
  )
  return {
    /** Null until both answers are there. */
    users: known?.users ?? null,
    leftovers: known?.leftovers ?? [],
    error: usage.error || projections.error,
    refresh,
  }
}
export type SecretDeliveries = ReturnType<typeof useSecretDeliveries>

/**
 * The resources of the group of a Secret, which hold the names of its users. A resource that is not among
 * them is hidden from the reader or was just deleted.
 */
export function useGroupResources({ resourceGroupId }: SecretMetadata) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  return useSecretQuery(
    ['resource-groups', 'complete-inventory', resourceGroupId],
    async (_token, signal) => {
      const page = (number: number) =>
        fetchResourceGroupResources(
          api.baseUrl,
          resourceGroupId,
          number,
          200,
          credential(),
          api.tenantId,
          signal,
        )
      const first = await page(1)
      const items: ResourceRegistration[] = [...first.items]
      for (let number = 2; items.length < first.totalCount; number++) {
        const next = await page(number)
        if (!next.items.length) break
        items.push(...next.items)
      }
      return items
    },
    { interval: 60000, resourceGroupId },
  )
}
export type GroupResources = ReturnType<typeof useGroupResources>
