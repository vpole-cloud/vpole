// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { ResourceGroupForm } from '../../components/ResourceGroupForm'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { EmptyState } from '../../ui/components'
import { PageHeader } from '../../ui/ResourcePage'
import { createResourceGroup } from './api'
import { groupList, groupType } from './pages'
import { resourceGroupPermissions } from './permissions'
import { useGroupWrites } from './useGroupWrites'

export function NewGroupPage() {
  const { navigation, tenant } = useAppServices()
  return (
    <div className="page">
      <PageHeader
        parent={{ label: groupList, href: navigation.href('resource-groups') }}
        title="New resource group"
      >
        A group keeps the parts of one application together.
      </PageHeader>
      {/* Without a group in the context: creating one needs the permission in every group. */}
      {tenant.can(resourceGroupPermissions.write) ? (
        <NewGroupForm />
      ) : (
        <EmptyState
          title={
            tenant.accessUnknown
              ? 'Checking your access…'
              : 'Your tenant access cannot create resource groups.'
          }
        />
      )}
    </div>
  )
}

function NewGroupForm() {
  const { api, navigation } = useAppServices()
  const writes = useGroupWrites()
  const [dirty, setDirty] = useState(false)
  useUnsavedChanges(dirty, 'New resource group')
  return (
    <ResourceGroupForm
      mode="create"
      submitStatus={writes.busy ? 'loading' : 'idle'}
      onDirtyChange={setDirty}
      onSubmit={(input) =>
        writes.run(
          (token, signal) => createResourceGroup(api.baseUrl, input, token, api.tenantId, signal),
          (group) =>
            navigation.openResource(
              { resourceTypeId: groupType, resourceId: group.id },
              { replace: true },
            ),
        )
      }
    />
  )
}
