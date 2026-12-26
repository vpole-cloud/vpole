// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, type ReactNode } from 'react'
import { BranchIcon, ChevronIcon, KeyIcon, LayersIcon, PeopleIcon } from '../../ui/icons'
import { useSubjectLinks } from './links'
import { RecordDetails } from './RecordDetails'
import { actorName, sentence, sentenceText, type Words } from './sentences'
import type { AuditActorKind, PlatformAuditRecord } from './types'
import type { ActivityAddress } from './filters'
import type { ListedRecord } from './useActivity'

const icons: Record<AuditActorKind, () => ReactNode> = {
  User: PeopleIcon,
  Credential: KeyIcon,
  Automation: BranchIcon,
  System: LayersIcon,
}

/** Who did what. The resources are links when they have a page. */
export function Sentence({ record, words }: { record: PlatformAuditRecord; words: Words }) {
  const links = useSubjectLinks()
  return (
    <>
      <strong>{actorName(record.actor, words)}</strong>
      {sentence(record, words).map((part, index) => {
        if (typeof part === 'string') return part
        const href = links.page(part.subject)
        return href ? (
          <a key={index} href={href}>
            {part.name}
          </a>
        ) : (
          <span key={index}>{part.name}</span>
        )
      })}
    </>
  )
}

/** One record: a sentence that opens to what else the record holds. */
export function ActivityRecord({
  record,
  words,
  open,
  onToggle,
  onlyBy,
}: {
  record: ListedRecord
  words: Words
  open: boolean
  onToggle: () => void
  /** The address of the records of one actor, for a reader who may open it. */
  onlyBy: (who: NonNullable<ActivityAddress['who']>) => string | undefined
}) {
  const detailsId = useId()
  const Icon = icons[record.actor.kind] ?? LayersIcon
  const at = new Date(record.occurredAtUtc)
  return (
    <li className="activity-record" data-testid={`audit-record-${record.id}`}>
      <div
        className="activity-record__row"
        onClick={(event) => {
          // The whole row opens for a pointer; the button below does it for everybody else.
          const target = event.target as Element
          if (!target.closest('a, button') && !window.getSelection()?.toString()) onToggle()
        }}
      >
        <span className="activity-record__icon">
          <Icon />
        </span>
        <p className="activity-record__sentence">
          <Sentence record={record} words={words} />
        </p>
        <time dateTime={record.occurredAtUtc} title={at.toLocaleString()}>
          {at.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
        </time>
        <button
          type="button"
          className="activity-record__toggle"
          aria-expanded={open}
          aria-controls={open ? detailsId : undefined}
          aria-label={`Details: ${sentenceText(record, words)}`}
          onClick={onToggle}
        >
          <ChevronIcon />
        </button>
      </div>
      {open && (
        <div id={detailsId} className="activity-record__details">
          <RecordDetails record={record} words={words} onlyBy={onlyBy} />
        </div>
      )}
    </li>
  )
}
