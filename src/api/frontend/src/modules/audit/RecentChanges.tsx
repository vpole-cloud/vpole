// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { RelativeTime } from '../../ui/RelativeTime'
import { Sentence } from './ActivityRecord'
import { auditPermissions } from './permissions'
import { useResourceRecords, useTenantPeople, useWords } from './useActivity'

interface Props {
  resourceType: string
  resourceId: string
  resourceGroupId: string
  /** The section with the whole activity. */
  allHref: string
}

/** The last three accepted actions of a resource; nothing for a reader without access to its activity. */
export function RecentChanges(props: Props) {
  const { tenant } = useAppServices()
  // Nothing loads before access confirms the read; see `ResourceActivity`.
  return tenant.can(auditPermissions.resourceRead, { resourceGroupId: props.resourceGroupId }) ? (
    <Changes {...props} />
  ) : null
}

function Changes({ resourceType, resourceId, allHref }: Props) {
  const records = useResourceRecords({ resourceType, resourceId, size: '3' })
  const result = records.resource
  const items = result?.kind === 'page' ? result.page.items : []
  const words = useWords(useTenantPeople(items), items, { type: resourceType, id: resourceId })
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
      {result && !items.length && (
        <p className="field__hint">No accepted changes are recorded yet.</p>
      )}
      {items.length > 0 && (
        <ol className="recent-changes">
          {items.map((record) => (
            <li key={record.id}>
              <p>
                <Sentence record={record} words={words} />
              </p>
              <p className="field__hint">
                <RelativeTime at={record.occurredAtUtc} />
              </p>
            </li>
          ))}
        </ol>
      )}
    </section>
  )
}
