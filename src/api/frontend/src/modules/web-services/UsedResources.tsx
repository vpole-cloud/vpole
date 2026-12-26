// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { groupContentInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice, StatusBadge } from '../../ui/components'
import { fetchGroupConnections } from '../resource-groups/api'
import type { GroupConnectionDto } from '../resource-groups/types'
import { webServiceType } from './pages'
import type { WebService } from './types'

const states = {
  Applied: { tone: 'done', label: 'Connected' },
  Pending: { tone: 'info', label: 'Connecting' },
  Failed: { tone: 'danger', label: 'Not connected' },
  Deleting: { tone: 'neutral', label: 'Disconnecting' },
} as const satisfies Record<GroupConnectionDto['status'], object>

/** The resources and secrets that a service uses, with the state of the connection to each. */
export function UsedResources({
  service,
  canConfigure,
}: {
  service: WebService
  canConfigure: boolean
}) {
  const { api, navigation, resourceTypes } = useAppServices()
  const { credential } = useApiScope(api)
  const { resourceGroupId } = service
  // The same read as on the page of the group: it names both ends, which the list of connections does not.
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'connections', resourceGroupId],
    interval: 60000,
    realtime: groupContentInterests(api.tenantId, resourceGroupId),
    resourceGroupId,
    load: (signal) =>
      fetchGroupConnections(api.baseUrl, resourceGroupId, credential(), api.tenantId, signal),
  })
  const page = read.resource
  const used = (page?.items ?? []).filter(
    ({ source }) => source.resourceType === webServiceType && source.resourceId === service.id,
  )
  const references = Object.values(service.spec.config.secretEnvironmentReferences ?? {})
  const secrets = new Set(references.map(({ secretId }) => secretId)).size
  return (
    <section className="panel" aria-label="Uses">
      <div className="panel__header">
        <h2 className="panel__title">Uses</h2>
        <a href={navigation.href('web-services', service.id, 'connections')}>
          {canConfigure ? 'Connect a resource' : 'All connections'}
        </a>
      </div>
      {read.failure && (
        <Notice tone="error">
          {read.failure} <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      {!page && !read.failure && <p className="field__hint">Loading connections…</p>}
      {page && page.items.length < page.totalCount && (
        <p className="field__hint">
          The group has more connections than this page reads, so some can be missing here.
        </p>
      )}
      {(used.length > 0 || secrets > 0) && (
        <ul className="used-resources">
          {used.map(({ id, destination, status }) => {
            const { resourceType, resourceId, name } = destination
            const type = resourceTypes.find((item) => item.id === resourceType)
            const { tone, label } = states[status]
            return (
              <li key={id}>
                <div>
                  {type ? (
                    <a href={navigation.resourceHref({ resourceTypeId: resourceType, resourceId })}>
                      {name ?? resourceId}
                    </a>
                  ) : (
                    (name ?? resourceId)
                  )}
                  <p className="field__hint">{type?.label ?? resourceType}</p>
                </div>
                <StatusBadge tone={tone}>{label}</StatusBadge>
              </li>
            )
          })}
          {secrets > 0 && (
            <li>
              Values of {secrets} {secrets === 1 ? 'secret' : 'secrets'}
            </li>
          )}
        </ul>
      )}
      {page && used.length + secrets === 0 && (
        <p className="field__hint">This service uses no other resource.</p>
      )}
    </section>
  )
}
