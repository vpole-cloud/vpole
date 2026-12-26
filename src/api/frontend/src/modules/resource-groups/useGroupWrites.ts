// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { resourceGroupPermissions } from './permissions'

/** What a write can change. */
const affected = [['resource-groups'], ['overview'], ['search'], ['operations'], ['audit-records']]

/**
 * The writes of one form or dialog: one at a time, and only while the reader keeps the permissions they
 * started with. Without a group the permissions are those in every group, as for creating one.
 */
export function useGroupWrites(groupId?: string) {
  const { api, tenant } = useAppServices()
  const { identity, invalidate, credential } = useProviderInvalidation(api)
  const context = groupId ? { resourceGroupId: groupId } : undefined
  const permissions = Object.values(resourceGroupPermissions).map((item) =>
    tenant.can(item, context),
  )
  const mutation = useScopedMutation(`${identity}:${groupId ?? ''}:${JSON.stringify(permissions)}`)
  return {
    busy: mutation.busy,
    failure: mutation.error,
    error: mutation.error instanceof Error ? mutation.error.message : '',
    clearError: mutation.clearError,
    /** `accepted` runs before the data is read again, and not when the page or tenant has changed. */
    async run<T>(
      command: (token: string | undefined, signal: AbortSignal) => Promise<T>,
      accepted?: (value: T) => void,
    ) {
      try {
        await mutation.run(
          (signal) => command(credential(), signal),
          async (value) => {
            accepted?.(value)
            await invalidate(affected)
          },
        )
      } catch (failure) {
        // A refusal often means that the shown data is old.
        void invalidate(affected)
        throw failure
      }
    },
  }
}
