// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import type { ResourceIdentity } from '../../shell/contracts'
import { Button, EmptyState, Notice } from '../../ui/components'
import { ConflictQuestion } from '../../ui/Settings'
import { problemsOf, type ChoiceProblems } from './choice'
import { focusProblem } from './focusProblem'
import './telemetry.css'
import type { UsableDestinations } from './useChoices'
import type { ChoiceDraft } from './useChoiceDraft'
import type { useTelemetryWrites } from './useTelemetryWrites'

/** The section that a form belongs to. */
export interface FormHome {
  label: string
  page: ResourceIdentity
}

/** Keeps a form with a draft while the reader looks at another section. */
export function KeptForm({
  shown,
  onDirtyChange,
  children,
}: {
  shown: boolean
  onDirtyChange: (dirty: boolean) => void
  children: (onDirtyChange: (dirty: boolean) => void) => ReactNode
}) {
  const [dirty, setDirty] = useState(false)
  const report = useCallback(
    (value: boolean) => {
      setDirty(value)
      onDirtyChange(value)
    },
    [onDirtyChange],
  )
  return shown || dirty ? <div hidden={!shown}>{children(report)}</div> : null
}

export function BackLink({ home }: { home: FormHome }) {
  const { navigation } = useAppServices()
  return (
    <p className="telemetry-back">
      <a href={navigation.resourceHref(home.page)}>Back to {home.label}</a>
    </p>
  )
}

/** Instead of a form that has nothing to change, or whose data is not there yet. */
export function NoForm({
  home,
  title,
  failure,
  onRetry,
}: {
  home: FormHome
  title: string
  failure?: string
  onRetry?: () => void
}) {
  return (
    <>
      <BackLink home={home} />
      <EmptyState title={title} error={Boolean(failure)}>
        {failure && (
          <>
            <p>{failure}</p>
            <Button onClick={onRetry}>Try again</Button>
          </>
        )}
      </EmptyState>
    </>
  )
}

/** A form with one choice under the tabs of a page. The caller keeps it mounted while it is dirty. */
export function ChoiceForm({
  label,
  home,
  shown,
  draft,
  destinations,
  writes,
  summaryTitle,
  summary,
  saveLabel,
  children,
  onSave,
}: {
  label: string
  home: FormHome
  /** False while the reader looks at another section. */
  shown: boolean
  draft: ChoiceDraft
  destinations: UsableDestinations
  writes: ReturnType<typeof useTelemetryWrites>
  summaryTitle: string
  summary: ReactNode
  saveLabel: string
  children: (problems: ChoiceProblems) => ReactNode
  /** Calls `saved` when the server has accepted the choice. */
  onSave: (saved: () => void) => void
}) {
  const { navigation } = useAppServices()
  const form = useRef<HTMLFormElement>(null)
  const visible = useRef(shown)
  useEffect(() => {
    visible.current = shown
  })
  const [checked, setChecked] = useState(false)
  const problems = problemsOf(draft.value, destinations.items)
  const invalid = Object.values(problems).some(Boolean)
  const close = () => {
    draft.close()
    // A reader who went to another section meanwhile stays there.
    if (visible.current) navigation.openResource(home.page, { replace: true })
  }
  return (
    <>
      <BackLink home={home} />
      <form
        ref={form}
        className="create-layout"
        aria-label={label}
        noValidate
        onSubmit={(event) => {
          event.preventDefault()
          if (writes.busy || !draft.changed) return
          setChecked(true)
          if (invalid || draft.conflict) return focusProblem(form.current)
          // A choice without an edit follows the saved one, but what the reader sends stays theirs.
          draft.change({})
          onSave(close)
        }}
      >
        <fieldset className="create-layout__fields" disabled={writes.busy}>
          {draft.conflict && (
            <ConflictQuestion
              text="Somebody else changed this choice while you were changing it."
              server="Use the saved choice"
              mine="Keep my choice"
              onResolve={(keep) => {
                writes.clearError()
                draft.resolve(keep)
              }}
            />
          )}
          {children(checked ? problems : {})}
        </fieldset>
        <section className="panel create-layout__summary" aria-label={summaryTitle}>
          <h2 className="panel__title">{summaryTitle}</h2>
          <dl className="create-summary">{summary}</dl>
          {writes.error instanceof Error && !draft.conflict && (
            <Notice tone="error">{writes.error.message}</Notice>
          )}
          <div className="create-layout__actions">
            <Button variant="primary" type="submit" disabled={writes.busy || !draft.changed}>
              {writes.busy ? 'Saving…' : saveLabel}
            </Button>
            <Button disabled={writes.busy} onClick={close}>
              Cancel
            </Button>
          </div>
        </section>
      </form>
    </>
  )
}
