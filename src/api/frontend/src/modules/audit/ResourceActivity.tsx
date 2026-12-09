// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { auditApi } from './api'
import { AuditRecordList } from './AuditRecordList'

/** The changes vPole accepted for one resource. Records restricted to admins appear only for them. */
export function ResourceActivity({
  resourceType,
  resourceId,
  active = true,
}: {
  resourceType: string
  resourceId: string
  active?: boolean
}) {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  const client = auditApi(api.baseUrl, scope.credential, api.tenantId)
  const role = tenant.active?.role ?? null
  return (
    <section className="resource-activity" aria-label="Resource activity">
      <AuditRecordList
        key={`${scope.identity}:${role}:${resourceType}:${resourceId}`}
        label="Activity"
        queryKey={['resource', resourceType, resourceId, role]}
        active={active}
        load={(after, signal) => client.resource(resourceType, resourceId, after, signal)}
        deniedMessage="Your tenant membership does not allow reading this activity."
        emptyMessage="No accepted changes are recorded for this resource yet."
      />
    </section>
  )
}
