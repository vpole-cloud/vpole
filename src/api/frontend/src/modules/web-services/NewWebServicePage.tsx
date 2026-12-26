// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { CreatePage } from '../../ui/ResourcePage'
import { NewWebServiceView } from './NewWebServiceView'
import { webServicesTitle, webServiceType } from './pages'
import { webServicePermissions } from './permissions'

/** The creation form as it was before the pages, until it moves to their design. */
export function NewWebServicePage() {
  const { api, tenant, navigation } = useAppServices()
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const [dirty, setDirty] = useState(false)
  useUnsavedChanges(dirty, 'New web service')
  return (
    <CreatePage
      parent={{ label: webServicesTitle, href: navigation.href('web-services') }}
      title="New web service"
      permission={webServicePermissions.write}
    >
      <NewWebServiceView
        groups={groups.items.filter((group) =>
          tenant.can(webServicePermissions.write, { resourceGroupId: group.id }),
        )}
        groupsStatus={groups.status}
        groupsError={groups.error}
        onRefreshGroups={groups.refresh}
        onDirtyChange={setDirty}
        onCreated={(id, section) =>
          navigation.openResource(
            {
              resourceTypeId: webServiceType,
              resourceId: id,
              section,
            },
            { replace: true },
          )
        }
      />
    </CreatePage>
  )
}
