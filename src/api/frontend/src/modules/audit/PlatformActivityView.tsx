// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { EmptyState } from '../../ui/components'
import { ActivityPage } from './ActivityPage'
import { auditApi } from './api'
import { platformSubjectTypes } from './labels'
import { usePlatformPeople } from './useActivity'

const deniedMessage = 'Platform activity is available to platform administrators.'

/** Platform operations for platform administrators: catalogs, the cluster, users, tenants and quotas. */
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
  // Open records belong to one reader.
  return <PlatformActivity key={scope.identity} />
}

function PlatformActivity() {
  const { api } = useAppServices()
  const scope = useApiScope(api)
  const people = usePlatformPeople()
  const client = auditApi(api.baseUrl, scope.credential)
  return (
    <ActivityPage
      title="Platform activity"
      label="Platform activity"
      queryKey={['platform']}
      load={client.platform}
      people={people}
      actors={['system']}
      resourceTypes={platformSubjectTypes}
      stranger="A person without recent records"
      deniedMessage={deniedMessage}
    />
  )
}
