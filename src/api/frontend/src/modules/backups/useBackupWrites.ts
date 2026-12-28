// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { backupPermissions } from './permissions'

/** What a write can change. The copies in the storage are left out: reading them asks the storage. */
const affected = [
  ['backups', 'destinations'],
  ['backups', 'policies'],
  ['backups', 'archives'],
  ['backups', 'operations'],
  ['postgres'],
  ['secrets'],
  ['resource-groups'],
  ['overview'],
  ['search'],
  ['audit-records'],
]

export type BackupWrites = ReturnType<typeof useBackupWrites>

/**
 * The writes of one page or dialog: one at a time, and only while the reader keeps the permissions
 * they started with. Without a group the permissions are those in any group, as for a creation form.
 */
export function useBackupWrites(resourceGroupId?: string) {
  const { api, tenant, notifications } = useAppServices()
  const { identity, invalidate } = useProviderInvalidation(api)
  const context = resourceGroupId ? { resourceGroupId } : inAnyGroup
  const permissions = Object.values(backupPermissions).map((item) => tenant.can(item, context))
  const mutation = useScopedMutation(`${identity}:${JSON.stringify(permissions)}`)
  return {
    busy: mutation.busy,
    error: mutation.error instanceof Error ? mutation.error.message : '',
    /** The code of the problem that the server answered with; empty for any other failure. */
    errorCode: mutation.error instanceof ApiError ? mutation.error.code : '',
    clearError: mutation.clearError,
    run<T>(
      command: (signal: AbortSignal) => Promise<T>,
      { message, accepted }: { message: string; accepted?: (value: T) => void },
    ) {
      void mutation
        .run(command, async (value) => {
          accepted?.(value)
          // Opening a page removes an earlier message.
          notifications.publish(message)
          await invalidate(affected)
        })
        // A refusal often means that the shown data is old.
        .catch(() => void invalidate(affected))
    },
  }
}
