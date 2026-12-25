// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { RelativeTime } from '../../ui/RelativeTime'
import { auditApi } from './api'
import { actionLabel, actorLabel, changeLabel } from './labels'
import { auditPermissions } from './permissions'

interface Props {
  resourceType: string
  resourceId: string
  resourceGroupId: string
  /** The section with the whole activity. */
  allHref: string
}

/** The last three accepted changes of a resource; nothing for a reader without access to its activity. */
export function RecentChanges(props: Props) {
  const { tenant } = useAppServices()
  // Nothing loads before access confirms the read; see `ResourceActivity`.
  return tenant.can(auditPermissions.resourceRead, { resourceGroupId: props.resourceGroupId }) ? (
    <Changes {...props} />
  ) : null
}

function Changes({ resourceType, resourceId, allHref }: Props) {
  const { api, tenant, resourceTypes } = useAppServices()
  const scope = useApiScope(api)
  const administratorRecords = tenant.can(auditPermissions.administratorRecordsRead)
  const records = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['audit-records', 'resource', resourceType, resourceId, administratorRecords, 'recent'],
    interval: 60000,
    load: (signal) =>
      auditApi(api.baseUrl, scope.credential, api.tenantId).resource(
        resourceType,
        resourceId,
        undefined,
        signal,
        '3',
      ),
  })
  const result = records.resource
  if (result?.kind === 'denied') return null
  return (
    <section className="panel" aria-label="Recent changes">
      <div className="panel__header">
        <h2 className="panel__title">Recent changes</h2>
        <a href={allHref}>All activity</a>
      </div>
      {records.error && (
        <Notice tone="error">
          {records.error} <Button onClick={() => void records.refresh()}>Try again</Button>
        </Notice>
      )}
      {!result && !records.error && <p className="field__hint">Loading changes…</p>}
      {result?.page.items.length === 0 && (
        <p className="field__hint">No accepted changes are recorded yet.</p>
      )}
      {Boolean(result?.page.items.length) && (
        <ol className="recent-changes">
          {result!.page.items.map((record) => (
            <li key={record.id}>
              <strong>{actionLabel(record.actionId)}</strong>
              {record.changes.length > 0 && <p>{record.changes.map(changeLabel).join(', ')}</p>}
              <p className="field__hint">
                {actorLabel(record.actor, resourceTypes)} ·{' '}
                <RelativeTime at={record.occurredAtUtc} />
              </p>
            </li>
          ))}
        </ol>
      )}
    </section>
  )
}
