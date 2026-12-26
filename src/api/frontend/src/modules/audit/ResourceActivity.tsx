// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import type { ListKind } from '../../ui/listState'
import { ActivityList } from './ActivityList'
import { activityQuery } from './filters'
import { recordMeaning } from './labels'
import { auditPermissions } from './permissions'
import { useResourceRecords, useTenantPeople, useWords } from './useActivity'

interface Props {
  resourceType: string
  resourceId: string
  /** The resource's group, when it has one. */
  resourceGroupId?: string
  active?: boolean
}

const actions: ListKind = {
  one: 'action',
  many: 'actions',
  purpose: 'What people, Git and vPole do with this resource appears here.',
}

/** The actions vPole accepted for one resource. Records restricted to admins appear only for them. */
export function ResourceActivity(props: Props) {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  // Nothing loads before access confirms the read, so a page cached under one record visibility
  // never holds records fetched with another.
  if (!tenant.can(auditPermissions.resourceRead, { resourceGroupId: props.resourceGroupId }))
    return null
  const administratorRecords = tenant.can(auditPermissions.administratorRecordsRead)
  return (
    <Records
      key={`${scope.identity}:${administratorRecords}:${props.resourceType}:${props.resourceId}`}
      {...props}
    />
  )
}

function Records({ resourceType, resourceId, active = true }: Props) {
  const { navigation, tenant } = useAppServices()
  const [cursors, setCursors] = useState<readonly string[]>([])
  const query = useResourceRecords({ resourceType, resourceId, cursor: cursors.at(-1), active })
  const records = query.resource?.kind === 'page' ? query.resource.page.items : []
  const words = useWords(useTenantPeople(records), records, { type: resourceType, id: resourceId })
  return (
    <ActivityList
      label="Resource activity"
      kind={actions}
      query={query}
      words={words}
      cursors={cursors}
      onCursors={setCursors}
      onlyBy={(who) =>
        tenant.can(auditPermissions.tenantRead)
          ? `${navigation.href('activity')}?${activityQuery({ who })}`
          : undefined
      }
      deniedMessage="Your tenant membership does not allow reading this activity."
      note={recordMeaning}
    />
  )
}
