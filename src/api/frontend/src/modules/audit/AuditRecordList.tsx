// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useScopedQuery } from '../../data/useScopedQuery'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice } from '../../ui/components'
import { actionLabel, actorLabel, changeLabel, resourceTypeLabel } from './labels'
import type { AuditPageResult, AuditRecord, PlatformAuditRecord } from './types'

type ListedRecord = PlatformAuditRecord & Partial<Pick<AuditRecord, 'visibility'>>

/**
 * Newest-first tenant or platform audit records with Newer/Older paging. Every key starts with
 * 'audit-records', so a console change can refetch the open timelines. Callers key this component by
 * tenant and role.
 */
export function AuditRecordList({
  label,
  queryKey,
  active = true,
  load,
  deniedMessage,
  emptyMessage,
}: {
  label: string
  queryKey: readonly unknown[]
  active?: boolean
  load: (after: string | undefined, signal: AbortSignal) => Promise<AuditPageResult<ListedRecord>>
  deniedMessage: string
  emptyMessage: string
}) {
  const { api } = useAppServices()
  const [cursors, setCursors] = useState<string[]>([])
  const cursor = cursors.at(-1)
  const records = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['audit-records', ...queryKey, cursor ?? null],
    active,
    load: (signal) => load(cursor, signal),
  })
  const result = records.resource
  const page = result?.kind === 'page' ? result.page : null
  return (
    <div className="audit-records">
      <div className="panel__header">
        <h2 className="panel__title">{label}</h2>
        <Button disabled={records.status === 'loading'} onClick={() => void records.refresh()}>
          Refresh activity
        </Button>
      </div>
      <p className="field__hint">
        Each entry is a change vPole accepted. It does not confirm that the change has been applied.
      </p>
      {records.error && (
        <Notice tone="error">
          {records.error} {page && 'The activity shown may be out of date.'}
        </Notice>
      )}
      {records.status === 'loading' && !result && <p className="field__hint">Loading activity…</p>}
      {result?.kind === 'denied' && (
        <EmptyState title="Activity unavailable">{deniedMessage}</EmptyState>
      )}
      {page && page.items.length === 0 && (
        <EmptyState title="No activity">
          {cursors.length ? 'No older activity.' : emptyMessage}
        </EmptyState>
      )}
      {page && page.items.length > 0 && (
        <ol className="audit-records__list" aria-label={label}>
          {page.items.map((record) => (
            <AuditRecordItem key={record.id} record={record} />
          ))}
        </ol>
      )}
      {(cursors.length > 0 || page?.nextCursor) && (
        <div className="row-actions">
          <Button
            disabled={cursors.length === 0}
            onClick={() => setCursors((current) => current.slice(0, -1))}
          >
            Newer activity
          </Button>
          <Button
            disabled={!hasHealthyCurrentQueryData(records) || !page?.nextCursor}
            onClick={() => {
              const next = page?.nextCursor
              if (next) setCursors((current) => [...current, next])
            }}
          >
            Older activity
          </Button>
        </div>
      )}
    </div>
  )
}

function AuditRecordItem({ record }: { record: ListedRecord }) {
  const { resourceTypes } = useAppServices()
  const [subject, ...related] = record.subjects
  return (
    <li className="audit-record" data-testid={`audit-record-${record.id}`}>
      <div className="audit-record__summary">
        <strong>{actionLabel(record.actionId)}</strong>
        <span className="field__hint">
          Change accepted{' '}
          <time dateTime={record.occurredAtUtc}>
            {new Date(record.occurredAtUtc).toLocaleString()}
          </time>
        </span>
      </div>
      <p className="audit-record__detail">
        By {actorLabel(record.actor, resourceTypes)}
        {subject && (
          <>
            {' '}
            on {resourceTypeLabel(subject.type, resourceTypes)}{' '}
            <span className="audit-record__name">{subject.name}</span>
          </>
        )}
        {related.map((item) => (
          <span key={`${item.type}:${item.id}`}>
            , {resourceTypeLabel(item.type, resourceTypes)} {item.name}
          </span>
        ))}
        {record.visibility === 'Administrators' && (
          <span className="field__hint"> · Admins only</span>
        )}
      </p>
      {record.changes.length > 0 && (
        <ul className="audit-record__changes" aria-label="Changed fields">
          {record.changes.map((change) => (
            <li key={change.field}>{changeLabel(change)}</li>
          ))}
        </ul>
      )}
    </li>
  )
}
