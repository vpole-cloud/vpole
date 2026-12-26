// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useNow } from '../../hooks/useNow'
import { Button, EmptyState } from '../../ui/components'
import { listState, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import './activity.css'
import { ActivityRecord } from './ActivityRecord'
import type { ActivityAddress } from './filters'
import { networkSourceLabel, networkSourceUrl } from './labels'
import type { Words } from './sentences'
import type { PlatformAuditRecord } from './types'
import type { ListedRecord, useActivityRecords } from './useActivity'

/**
 * Newest-first records of a tenant, a resource or the installation, grouped by day. Callers key it by the
 * tenant and the reader's record visibility.
 */
export function ActivityList({
  label,
  kind,
  query,
  words,
  cursors,
  onCursors,
  onlyBy = () => undefined,
  deniedMessage,
  noMatch,
  onClearFilters,
  note,
}: {
  label: string
  kind: ListKind
  query: ReturnType<typeof useActivityRecords>
  words: Words
  /** The cursor of every page up to this one. */
  cursors: readonly string[]
  onCursors: (cursors: readonly string[]) => void
  onlyBy?: (who: NonNullable<ActivityAddress['who']>) => string | undefined
  deniedMessage: string
  /** What the filters did not find. */
  noMatch?: string
  onClearFilters?: () => void
  /** What a record means, where no heading says it. */
  note?: string
}) {
  // Open records stay open while the page reads itself again.
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set())
  const toggle = (id: string) => {
    const next = new Set(open)
    if (!next.delete(id)) next.add(id)
    setOpen(next)
  }
  const result = query.resource
  if (result?.kind === 'denied')
    return <EmptyState title="Activity unavailable">{deniedMessage}</EmptyState>
  const page = result?.page
  const records = page?.items ?? []
  const laterPage = cursors.length > 0
  const next = page?.nextCursor
  const state = listState(query, records.length, {
    filtered: Boolean(onClearFilters),
    laterPage,
  })
  return (
    <div className="activity" role="region" aria-label={label}>
      <ResourceList
        kind={kind}
        state={state}
        read={query}
        plain
        noMatch={noMatch}
        onClearFilters={onClearFilters}
        onFirstPage={() => onCursors([])}
      >
        <Days
          records={records}
          words={words}
          isOpen={(id) => open.has(id)}
          onToggle={toggle}
          onlyBy={onlyBy}
        />
      </ResourceList>
      {(laterPage || next) && (
        <nav className="row-actions" aria-label={`Pages of ${label}`}>
          {laterPage && <Button onClick={() => onCursors(cursors.slice(0, -1))}>Show newer</Button>}
          <Button
            disabled={!hasHealthyCurrentQueryData(query) || !next}
            onClick={() => next && onCursors([...cursors, next])}
          >
            Show older
          </Button>
        </nav>
      )}
      <Footnote note={note} records={records} retentionDays={page?.retentionDays} />
    </div>
  )
}

const startOfDay = (time: number) => new Date(time).setHours(0, 0, 0, 0)

function dayName(day: number, now: number) {
  const today = startOfDay(now)
  if (day === today) return 'Today'
  if (day === startOfDay(today - 1)) return 'Yesterday'
  return new Date(day).toLocaleDateString('en-GB', {
    day: 'numeric',
    month: 'long',
    ...(new Date(day).getFullYear() !== new Date(now).getFullYear() && { year: 'numeric' }),
  })
}

function Days({
  records,
  words,
  isOpen,
  onToggle,
  onlyBy,
}: {
  records: readonly ListedRecord[]
  words: Words
  isOpen: (id: string) => boolean
  onToggle: (id: string) => void
  onlyBy: (who: NonNullable<ActivityAddress['who']>) => string | undefined
}) {
  const now = useNow()
  const days = new Map<number, ListedRecord[]>()
  for (const record of records) {
    const day = startOfDay(Date.parse(record.occurredAtUtc))
    days.set(day, [...(days.get(day) ?? []), record])
  }
  return [...days].map(([day, items]) => (
    <section key={day} className="panel activity-day" aria-label={dayName(day, now)}>
      <h2 className="panel__title">{dayName(day, now)}</h2>
      <ol>
        {items.map((record) => (
          <ActivityRecord
            key={record.id}
            record={record}
            words={words}
            open={isOpen(record.id)}
            onToggle={() => onToggle(record.id)}
            onlyBy={onlyBy}
          />
        ))}
      </ol>
    </section>
  ))
}

/** One credit per distinct text and link: several files of one provider ask for the same credit. */
function credits(records: readonly PlatformAuditRecord[]) {
  const found = new Map<string, { label: string; url: string | null }>()
  for (const { requestContext } of records)
    for (const source of requestContext?.network?.sources ?? []) {
      const credit = { label: networkSourceLabel(source), url: networkSourceUrl(source) }
      found.set(`${credit.label}\n${credit.url ?? ''}`, credit)
    }
  return [...found.values()]
}

/** What is true for every record of the page, said once and without opening one. */
function Footnote({
  note,
  records,
  retentionDays,
}: {
  note?: string
  records: readonly PlatformAuditRecord[]
  retentionDays?: number
}) {
  const sources = credits(records)
  if (!retentionDays && !sources.length) return null
  return (
    <p className="field__hint activity-footnote">
      {note && `${note} `}
      {retentionDays && `Kept for ${retentionDays === 1 ? '1 day' : `${retentionDays} days`}.`}
      {sources.length > 0 && (
        <>
          {' '}
          Location data:{' '}
          {sources.map(({ label, url }, index) => (
            <span key={`${label}\n${url}`}>
              {index > 0 && ', '}
              {url ? (
                <a href={url} target="_blank" rel="noopener noreferrer">
                  {label}
                </a>
              ) : (
                label
              )}
            </span>
          ))}
          .
        </>
      )}
    </p>
  )
}
