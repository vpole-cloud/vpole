// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { readWho, validDays, whoValue, type ActivityAddress, type When } from './filters'
import type { Person } from './people'

type Filters = Omit<ActivityAddress, 'after'>
interface Choice {
  value: string
  label: string
}

/** The filters of an Activity page. A choice applies at once; nobody has to know an ID. */
export function ActivityFilters({
  filters,
  onChange,
  people,
  others,
  resourceTypes,
}: {
  filters: Filters
  onChange: (filters: Filters) => void
  people: readonly (Person & { name: string })[]
  /** The choices of "Who" that are not a person. */
  others: readonly Choice[]
  resourceTypes: readonly { id: string; label: string }[]
}) {
  const { who, resource, when } = filters
  return (
    <div className="activity-filters" role="group" aria-label="Activity filters">
      <Select
        label="Who"
        value={whoValue(who)}
        choices={[
          { value: '', label: 'Everyone' },
          ...people.map(({ userId, name }) => ({ value: `user:${userId}`, label: name })),
          ...others,
        ]}
        onChange={(value) => onChange({ ...filters, who: readWho(value) })}
      />
      <Select
        label="Resource"
        value={resource ?? ''}
        choices={[
          { value: '', label: 'All types' },
          ...resourceTypes.map(({ id, label }) => ({ value: id, label })),
        ]}
        onChange={(value) => onChange({ ...filters, resource: value || undefined })}
      />
      <WhenFilter when={when} onChange={(value) => onChange({ ...filters, when: value })} />
    </div>
  )
}

function Select({
  label,
  value,
  choices,
  onChange,
}: {
  label: string
  value: string
  choices: readonly Choice[]
  onChange: (value: string) => void
}) {
  return (
    <label>
      {label}
      <select
        className="field__control"
        value={value}
        onChange={(event) => onChange(event.target.value)}
      >
        {choices.map((choice) => (
          <option key={choice.value} value={choice.value}>
            {choice.label}
          </option>
        ))}
      </select>
    </label>
  )
}

const chosenDays = 'dates'

function WhenFilter({ when, onChange }: { when?: When; onChange: (when?: When) => void }) {
  const days = when && !('period' in when) ? when : undefined
  /** The days being entered, which count only when they are a valid period. */
  const [draft, setDraft] = useState<{ from?: string; to?: string }>()
  // Back, Forward and "Clear filters" change the address without this form.
  const applied = JSON.stringify(when ?? null)
  const [seen, setSeen] = useState(applied)
  if (seen !== applied) {
    setSeen(applied)
    setDraft(undefined)
  }
  const shown = draft ?? days
  const enter = (change: { from?: string; to?: string }) => {
    const next = { ...shown, ...change }
    setDraft(next)
    if (validDays(next)) onChange({ from: next.from || undefined, to: next.to || undefined })
    else if (!next.from && !next.to) onChange(undefined)
  }
  const wrong = Boolean(draft?.from && draft.to && !validDays(draft))
  return (
    <>
      <Select
        label="When"
        value={shown ? chosenDays : when && 'period' in when ? when.period : ''}
        choices={[
          { value: '', label: 'Any time' },
          { value: '24h', label: 'Last 24 hours' },
          { value: '7d', label: 'Last 7 days' },
          { value: chosenDays, label: 'Choose dates' },
        ]}
        onChange={(value) => {
          setDraft(value === chosenDays ? {} : undefined)
          if (value === '24h' || value === '7d') onChange({ period: value })
          // The records stay as they were until a day is chosen.
          else if (value !== chosenDays) onChange(undefined)
        }}
      />
      {shown && (
        <>
          {(['from', 'to'] as const).map((side) => (
            <label key={side}>
              {side === 'from' ? 'From' : 'To'}
              <input
                className="field__control"
                type="date"
                value={shown[side] ?? ''}
                aria-invalid={wrong || undefined}
                aria-describedby={wrong ? 'activity-days-problem' : undefined}
                onChange={(event) => enter({ [side]: event.target.value })}
              />
            </label>
          ))}
          {wrong && (
            <p id="activity-days-problem" className="field-error" role="alert">
              The first day must not be after the last one.
            </p>
          )}
        </>
      )}
    </>
  )
}
