// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { EmptyState } from '../../ui/components'
import { ActivityFilters } from './ActivityView'
import { auditApi } from './api'
import { AuditRecordList } from './AuditRecordList'
import { platformSubjectTypes } from './labels'
import type { TenantAuditFilter } from './types'

const deniedMessage = 'Platform activity is available to platform administrators.'

/** Platform operations for platform administrators: catalogs, deployment targets, users, tenants and quotas. */
export function PlatformActivityView() {
  const { api, auth } = useAppServices()
  const scope = useApiScope(api)
  if (!auth.isPlatformAdmin)
    return (
      <section className="panel">
        <h1>Platform activity</h1>
        <EmptyState title="Activity unavailable">{deniedMessage}</EmptyState>
      </section>
    )
  // Filters and pages belong to one reader.
  return <PlatformActivity key={scope.identity} />
}

function PlatformActivity() {
  const { api } = useAppServices()
  const scope = useApiScope(api)
  const [filter, setFilter] = useState<TenantAuditFilter>({})
  const client = auditApi(api.baseUrl, scope.credential)
  return (
    <section className="panel" aria-label="Platform activity">
      <h1>Platform activity</h1>
      <ActivityFilters onApply={setFilter} subjectTypes={platformSubjectTypes} />
      <AuditRecordList
        key={JSON.stringify(filter)}
        label="Platform activity"
        queryKey={['platform', filter]}
        load={(after, signal) => client.platform(filter, after, signal)}
        deniedMessage={deniedMessage}
        emptyMessage="No accepted platform changes match these filters."
      />
    </section>
  )
}
