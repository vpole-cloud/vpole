// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { telemetryPermissions } from './permissions'

/** What a write can change. A destination binds its secrets, and it is a resource of its group. */
const affected = [
  ['telemetry'],
  ['secrets'],
  ['resource-groups'],
  ['overview'],
  ['search'],
  ['audit-records'],
]

/**
 * The writes of one page or dialog: one at a time, and only while the reader keeps the permissions
 * they started with. Without a group the permissions are those in any group, as for a creation form.
 */
export function useTelemetryWrites(resourceGroupId?: string) {
  const { api, tenant, notifications } = useAppServices()
  const { identity, invalidate } = useProviderInvalidation(api)
  const context = resourceGroupId ? { resourceGroupId } : inAnyGroup
  const permissions = Object.values(telemetryPermissions).map((item) => tenant.can(item, context))
  const mutation = useScopedMutation(`${identity}:${JSON.stringify(permissions)}`)
  return {
    busy: mutation.busy,
    /** The refusal itself, because a form shows some of them beside a field. */
    error: mutation.error,
    clearError: mutation.clearError,
    run<T>(
      command: (signal: AbortSignal) => Promise<T>,
      {
        message,
        accepted,
      }: { message: string | ((value: T) => string); accepted?: (value: T) => void },
    ) {
      void mutation
        .run(command, async (value) => {
          accepted?.(value)
          // Opening a page removes an earlier message.
          notifications.publish(typeof message === 'string' ? message : message(value))
          await invalidate(affected)
        })
        // A refusal often means that the shown data is old.
        .catch(() => void invalidate(affected))
    },
  }
}
