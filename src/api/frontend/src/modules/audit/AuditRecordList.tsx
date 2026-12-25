// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useScopedQuery } from '../../data/useScopedQuery'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice } from '../../ui/components'
import { listState, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import {
  actionLabel,
  actorLabel,
  changeLabel,
  networkOwnerLabel,
  networkPlaceLabel,
  networkSourceLabel,
  networkSourceUrl,
  resourceTypeLabel,
} from './labels'
import type {
  AuditNetworkSource,
  AuditPageResult,
  AuditRecord,
  AuditRequestContext,
  AuditSubject,
  PlatformAuditRecord,
} from './types'

type ListedRecord = PlatformAuditRecord & Partial<Pick<AuditRecord, 'visibility'>>

/**
 * Newest-first tenant or platform audit records with Newer/Older paging. Every key starts with
 * 'audit-records', so a console change can refetch the open timelines. Callers key this component by
 * tenant and the reader's record visibility.
 */
export function AuditRecordList({
  label,
  queryKey,
  active = true,
  live = false,
  load,
  deniedMessage,
  emptyMessage,
  list,
}: {
  label: string
  queryKey: readonly unknown[]
  active?: boolean
  /** For a page that updates itself: no refresh button, only "Try again" after a failed read. */
  live?: boolean
  load: (after: string | undefined, signal: AbortSignal) => Promise<AuditPageResult<ListedRecord>>
  deniedMessage: string
  emptyMessage?: string
  /** For the main list of a page: its words, and its filters when some are set. */
  list?: { kind: ListKind; onClearFilters?: () => void }
}) {
  const { api } = useAppServices()
  // The pages of one filter mean nothing for another. The list itself stays, and keeps the focus.
  const source = JSON.stringify(queryKey)
  const [paging, setPaging] = useState<{ source: string; cursors: string[] }>({
    source,
    cursors: [],
  })
  if (paging.source !== source) setPaging({ source, cursors: [] })
  const cursors = paging.source === source ? paging.cursors : []
  const setCursors = (next: string[]) => setPaging({ source, cursors: next })
  const cursor = cursors.at(-1)
  const records = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['audit-records', ...queryKey, cursor ?? null],
    active,
    interval: live ? 60000 : false,
    load: (signal) => load(cursor, signal),
  })
  const result = records.resource
  const page = result?.kind === 'page' ? result.page : null
  const rows = page && page.items.length > 0 && (
    <ol className="audit-records__list" aria-label={label}>
      {page.items.map((record) => (
        <AuditRecordItem key={record.id} record={record} />
      ))}
    </ol>
  )
  return (
    <div className="audit-records">
      <div className="panel__header">
        <h2 className="panel__title">{label}</h2>
        {!live && (
          <Button disabled={records.status === 'loading'} onClick={() => void records.refresh()}>
            Refresh activity
          </Button>
        )}
      </div>
      <p className="field__hint">
        Each entry is a change vPole accepted. It does not confirm that the change has been applied.
      </p>
      {!list && records.error && (
        <Notice tone="error">
          {records.error} {page && 'The activity shown may be out of date.'}{' '}
          {live && <Button onClick={() => void records.refresh()}>Try again</Button>}
        </Notice>
      )}
      {!list && records.status === 'loading' && !result && (
        <p className="field__hint">Loading activity…</p>
      )}
      {result?.kind === 'denied' && (
        <EmptyState title="Activity unavailable">{deniedMessage}</EmptyState>
      )}
      {!list && page && page.items.length === 0 && (
        <EmptyState title="No activity">
          {cursors.length ? 'No older activity.' : emptyMessage}
        </EmptyState>
      )}
      {!list
        ? rows
        : result?.kind !== 'denied' && (
            <ResourceList
              kind={list.kind}
              state={listState(records, page?.items.length ?? 0, {
                filtered: Boolean(list.onClearFilters),
                laterPage: cursors.length > 0,
              })}
              read={records}
              onClearFilters={list.onClearFilters}
              onFirstPage={() => setCursors([])}
            >
              {rows}
            </ResourceList>
          )}
      {(cursors.length > 0 || page?.nextCursor) && (
        <div className="row-actions">
          <Button disabled={cursors.length === 0} onClick={() => setCursors(cursors.slice(0, -1))}>
            Newer activity
          </Button>
          <Button
            disabled={!hasHealthyCurrentQueryData(records) || !page?.nextCursor}
            onClick={() => {
              const next = page?.nextCursor
              if (next) setCursors([...cursors, next])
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
            <span className="audit-record__name">{subjectName(subject)}</span>
          </>
        )}
        {related.map((item, index) => (
          <span key={`${item.type}:${item.id ?? `hidden-${index}`}`}>
            , {resourceTypeLabel(item.type, resourceTypes)} {subjectName(item)}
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
      {record.requestContext && <RequestContextDetail context={record.requestContext} />}
    </li>
  )
}

/** A subject in a group the reader cannot see is named only as hidden. */
function subjectName(subject: AuditSubject) {
  return subject.hidden ? 'in a hidden resource group' : subject.name
}

/** The request's origin, shown to tenant administrators and platform admins, with source credits. */
function RequestContextDetail({ context }: { context: AuditRequestContext }) {
  const { network } = context
  const origin = [
    context.clientAddress ? `From ${context.clientAddress}` : null,
    network && networkPlaceLabel(network),
    network && networkOwnerLabel(network),
  ].filter((part): part is string => Boolean(part))
  const client = [
    context.userAgent ? `User agent: ${context.userAgent}` : null,
    context.sessionId ? `Session ${context.sessionId}` : null,
  ].filter((part): part is string => Boolean(part))
  return (
    <div className="audit-record__request" role="group" aria-label="Request">
      {origin.length > 0 && <p className="audit-record__detail">{origin.join(' · ')}</p>}
      {client.length > 0 && <p className="field__hint">{client.join(' · ')}</p>}
      {network && network.sources.length > 0 && (
        <p className="field__hint">
          Network data:{' '}
          {credits(network.sources).map(({ source, label, url }, index) => {
            const title = `${source.provider}, ${source.database}, built ${new Date(
              source.builtAtUtc,
            ).toLocaleDateString()}`
            return (
              <span key={index}>
                {index > 0 && ', '}
                {url ? (
                  <a href={url} target="_blank" rel="noopener noreferrer" title={title}>
                    {label}
                  </a>
                ) : (
                  <span title={title}>{label}</span>
                )}
              </span>
            )
          })}
        </p>
      )}
    </div>
  )
}

/** One credit per distinct text and link: several files of one provider ask for the same credit. */
function credits(sources: AuditNetworkSource[]) {
  const seen = new Set<string>()
  return sources
    .map((source) => ({ source, label: networkSourceLabel(source), url: networkSourceUrl(source) }))
    .filter(({ label, url }) => {
      const key = `${label}\n${url ?? ''}`
      if (seen.has(key)) return false
      seen.add(key)
      return true
    })
}
