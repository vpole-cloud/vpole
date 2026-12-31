// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useApiScope } from '../data/useApiScope'
import { useScopedQuery } from '../data/useScopedQuery'
import { groupContentInterests } from '../realtime/resourceInterests'
import { useAppServices } from '../shell/AppContext'
import { fetchGroupConnections } from '../modules/resource-groups/api'
import type { GroupConnectionDto } from '../modules/resource-groups/types'
import { Button, Notice, StatusBadge } from './components'
import { suspensionText } from './deletion/deletionTexts'

const states = {
  Applied: { tone: 'done', label: 'Connected' },
  Pending: { tone: 'info', label: 'Connecting' },
  Failed: { tone: 'danger', label: 'Not connected' },
  Suspended: { tone: 'neutral', label: 'Suspended' },
  Deleting: { tone: 'neutral', label: 'Disconnecting' },
} as const satisfies Record<GroupConnectionDto['status'], object>

/** The resources and secrets that an application uses, with the state of the connection to each. */
export function UsedResources({
  resourceType: type,
  resourceId: id,
  resourceGroupId,
  secretIds,
  nothing,
  action,
}: {
  resourceType: string
  resourceId: string
  resourceGroupId: string
  /** The secrets whose values it reads; the same one can come several times. Undefined while nobody knows them. */
  secretIds: readonly string[] | undefined
  /** Says that it uses nothing. */
  nothing: string
  action?: ReactNode
}) {
  const { api, navigation, resourceTypes } = useAppServices()
  const { credential } = useApiScope(api)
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
    ({ source }) => source.resourceType === type && source.resourceId === id,
  )
  const secrets = new Set(secretIds).size
  return (
    <section className="panel" aria-label="Uses">
      <div className="panel__header">
        <h2 className="panel__title">Uses</h2>
        {action}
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
          {used.map(({ id, destination, status, suspension }) => {
            const { resourceType, resourceId, name } = destination
            const registered = resourceTypes.find((item) => item.id === resourceType)
            const { tone, label } = states[status]
            return (
              <li key={id}>
                <div>
                  {registered ? (
                    <a href={navigation.resourceHref({ resourceTypeId: resourceType, resourceId })}>
                      {name ?? resourceId}
                    </a>
                  ) : (
                    (name ?? resourceId)
                  )}
                  <p className="field__hint">{registered?.label ?? resourceType}</p>
                  {status === 'Suspended' && (
                    <p className="field__hint">{suspensionText(suspension)}</p>
                  )}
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
      {!secretIds && <p className="field__hint">It is not known yet which secrets it uses.</p>}
      {page && secretIds && used.length + secrets === 0 && <p className="field__hint">{nothing}</p>}
    </section>
  )
}
