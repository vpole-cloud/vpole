// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import type { DeletionPlan } from '../../data/deletionPlan'
import { Button, Field, Notice } from '../components'
import { DeletionPlanParts } from './DeletionPlanParts'

/** The plan as it is read before the confirmation. */
export type DeletionPlanRead =
  | { status: 'loading' }
  | { status: 'failed'; error: string }
  | {
      status: 'ready'
      plan: DeletionPlan
      /** The plan that the user confirmed and that was refused, because it was out of date. */
      previous?: DeletionPlan | null
    }

/** What stands between the title and the buttons, in the dialog and on the page. */
export function DeletionQuestion({
  read,
  failure,
  onRetry,
  children,
}: {
  read: DeletionPlanRead
  /** Why the deletion was refused for another reason than the plan. */
  failure?: string | null
  onRetry: () => void
  /** A choice below the plan. */
  children?: ReactNode
}) {
  if (read.status === 'loading') return <p>Looking up what this deletes and who uses it…</p>
  if (read.status === 'failed')
    return (
      <Notice tone="error">
        <p>
          vPole could not find out what this deletes, so nothing can be deleted yet. {read.error}
        </p>
        <Button onClick={onRetry}>Try again</Button>
      </Notice>
    )
  const { plan, previous } = read
  return (
    <>
      {previous && (
        <Notice tone="warning">
          Something changed after you opened this plan, so nothing was deleted. Check the plan
          again.
        </Notice>
      )}
      <DeletionPlanParts plan={plan} previous={previous} />
      {children}
      {failure && <Notice tone="error">{failure}</Notice>}
    </>
  )
}

/** Asks for the name when the plan needs it. It stands beside the buttons, which wait for it. */
export function DeletionNameField({
  read,
  value,
  onChange,
}: {
  read: DeletionPlanRead
  value: string
  onChange: (value: string) => void
}) {
  if (read.status !== 'ready' || !read.plan.nameRequired || read.plan.blockers.length) return null
  return (
    <Field label={`Type “${read.plan.resource.name}” to confirm`}>
      <input
        className="field__control"
        autoComplete="off"
        value={value}
        onChange={(event) => onChange(event.target.value)}
      />
    </Field>
  )
}
