// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { catalogId } from '../../shell/workspaceState'
import { ConfirmationDialog, Notice } from '../../ui/components'
import { deleteResourceGroup, fetchResourceGroupResources } from './api'
import { groupType } from './pages'
import type { ResourceGroup } from './types'
import { useGroupWrites } from './useGroupWrites'

export function DeleteGroup({ group, onCancel }: { group: ResourceGroup; onCancel: () => void }) {
  const { api, navigation, notifications } = useAppServices()
  const origin = useApiScope(api)
  const writes = useGroupWrites(group.id)
  // The number of the group itself is not read again while the page is open.
  const resources = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'resources', group.id, 1, 1],
    resourceGroupId: group.id,
    load: (signal) =>
      fetchResourceGroupResources(
        api.baseUrl,
        group.id,
        1,
        1,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const total = resources.resource?.totalCount ?? 0
  return (
    <ConfirmationDialog
      title={`Delete ${group.name}?`}
      confirmLabel="Delete group"
      busy={writes.busy}
      confirmDisabled={total > 0}
      onCancel={onCancel}
      onConfirm={() =>
        void writes
          .run(
            (token, signal) =>
              deleteResourceGroup(api.baseUrl, group.id, token, api.tenantId, signal),
            () => {
              // Opening a page removes an earlier message.
              navigation.openResource(
                { resourceTypeId: groupType, resourceId: catalogId },
                { replace: true },
              )
              notifications.publish(`${group.name} is being deleted.`)
            },
          )
          .catch(() => {})
      }
    >
      {total > 0 ? (
        <p>
          The group still has {total} resource{total === 1 ? '' : 's'}. Delete{' '}
          {total === 1 ? 'it' : 'them'} first.
        </p>
      ) : (
        <p>
          Roles in this group end. A member without another role leaves the tenant and keeps the
          account. A pending invitation without another role is revoked.
        </p>
      )}
      {writes.error && <Notice tone="error">{writes.error}</Notice>}
    </ConfirmationDialog>
  )
}
