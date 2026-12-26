// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { EmptyState } from '../../ui/components'
import { ActivityPage } from './ActivityPage'
import { auditApi } from './api'
import { tenantSubjectTypes } from './labels'
import { auditPermissions } from './permissions'
import { useTenantPeople } from './useActivity'

const deniedMessage = 'Your access does not include tenant activity.'

/** Tenant-wide audit history for readers with `pole/audit.tenant.read`, including deleted resources until records expire. */
export function ActivityView() {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  if (!tenant.can(auditPermissions.tenantRead))
    return (
      <section className="panel">
        <h1>Activity</h1>
        <EmptyState title="Activity unavailable">{deniedMessage}</EmptyState>
      </section>
    )
  // Open records belong to one reader, tenant and record visibility.
  const administratorRecords = tenant.can(auditPermissions.administratorRecordsRead)
  return (
    <TenantActivity
      key={`${scope.identity}:${administratorRecords}`}
      administratorRecords={administratorRecords}
    />
  )
}

function TenantActivity({ administratorRecords }: { administratorRecords: boolean }) {
  const { api } = useAppServices()
  const scope = useApiScope(api)
  const people = useTenantPeople()
  const client = auditApi(api.baseUrl, scope.credential, api.tenantId)
  return (
    <ActivityPage
      title="Activity"
      label="Tenant activity"
      queryKey={['tenant', administratorRecords]}
      load={client.tenant}
      people={people}
      actors={['automation', 'credential', 'system']}
      resourceTypes={tenantSubjectTypes}
      // Only the whole list of members says that somebody is not one of them.
      stranger={people.complete ? 'A person who is not a member' : 'A person'}
      deniedMessage={deniedMessage}
    />
  )
}
