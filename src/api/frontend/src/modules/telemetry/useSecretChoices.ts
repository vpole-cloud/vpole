// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchSecrets } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import type { SecretMetadata } from '../../types'
import { secretPermissions } from '../secrets/permissions'

export type SecretChoice = Pick<SecretMetadata, 'id' | 'name' | 'keyNames'>

/** The secrets that a destination of this group and isolation scope can use, and the names of all others. */
export function useSecretChoices(resourceGroupId: string, isolationScopeId: string) {
  const { api, tenant } = useAppServices()
  const { credential } = useApiScope(api)
  /** Created here and not in the list yet. */
  const [added, setAdded] = useState<(SecretChoice & { isolationScopeId: string })[]>([])
  const mayRead = tenant.can(secretPermissions.read, inAnyGroup)
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['secrets', 'telemetry-choices'],
    enabled: mayRead,
    load: async (signal) => {
      const items: SecretMetadata[] = []
      let after: string | undefined
      do {
        const page = await fetchSecrets(api.baseUrl, after, credential(), api.tenantId, signal)
        items.push(...page.items)
        after = page.nextCursor ?? undefined
      } while (after)
      return items
    },
  })
  const known = read.resource ?? []
  const choices: SecretChoice[] = known.filter(
    (item) =>
      item.resourceGroupId === resourceGroupId &&
      item.isolationScopeId === isolationScopeId &&
      item.lifecycle === 'Active' &&
      // A credential that a resource manages is not a header value.
      !item.managedBy,
  )
  const missing = added.filter(
    (item) => item.isolationScopeId === isolationScopeId && !known.some(({ id }) => id === item.id),
  )
  const all = [...choices, ...missing].sort((one, other) => one.name.localeCompare(other.name))
  return {
    choices: all,
    read,
    /** Neither the list nor a failure is here yet. */
    loading: mayRead && read.resource === null && !read.failure,
    nameOf: (id: string) => [...known, ...missing].find((item) => item.id === id)?.name,
    add: (choice: SecretChoice) =>
      setAdded((before) => [...before, { ...choice, isolationScopeId }]),
  }
}
export type SecretChoices = ReturnType<typeof useSecretChoices>
