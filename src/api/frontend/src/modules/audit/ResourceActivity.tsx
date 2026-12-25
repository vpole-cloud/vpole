// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { auditApi } from './api'
import { AuditRecordList } from './AuditRecordList'
import { auditPermissions } from './permissions'

/** The changes vPole accepted for one resource. Records restricted to admins appear only for them. */
export function ResourceActivity({
  resourceType,
  resourceId,
  resourceGroupId,
  active = true,
  live = false,
}: {
  resourceType: string
  resourceId: string
  /** The resource's group, when it has one. */
  resourceGroupId?: string
  active?: boolean
  /** For a page that updates itself: no refresh button, only "Try again" after a failed read. */
  live?: boolean
}) {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  const client = auditApi(api.baseUrl, scope.credential, api.tenantId)
  // Administrator records and request context change what a read returns, so they partition the cache.
  const administratorRecords = tenant.can(auditPermissions.administratorRecordsRead)
  // Nothing loads before access confirms the read, so a page cached under one record visibility
  // never holds records fetched with another.
  if (!tenant.can(auditPermissions.resourceRead, { resourceGroupId })) return null
  return (
    <section className="resource-activity" aria-label="Resource activity">
      <AuditRecordList
        key={`${scope.identity}:${administratorRecords}:${resourceType}:${resourceId}`}
        label="Activity"
        queryKey={['resource', resourceType, resourceId, administratorRecords]}
        active={active}
        live={live}
        load={(after, signal) => client.resource(resourceType, resourceId, after, signal)}
        deniedMessage="Your tenant membership does not allow reading this activity."
        emptyMessage="No accepted changes are recorded for this resource yet."
      />
    </section>
  )
}
