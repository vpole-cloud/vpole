// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { DeletionStep } from '../../data/deletionPlan'
import { Button, StatusBadge, type StatusTone } from '../components'
import './deletion.css'

const states: Record<DeletionStep['state'], { tone: StatusTone; label: string }> = {
  Waiting: { tone: 'neutral', label: 'Waiting' },
  Running: { tone: 'info', label: 'Working' },
  Done: { tone: 'done', label: 'Done' },
  Failed: { tone: 'danger', label: 'Failed' },
}

/** What a confirmed deletion has done, on the page of the resource until the resource is gone. */
export function DeletionProgress({
  name,
  steps,
  busy = false,
  onRetry,
}: {
  name: string
  steps: readonly DeletionStep[]
  busy?: boolean
  /** Missing for a reader who may not delete the resource. */
  onRetry?: (step: DeletionStep) => void
}) {
  const failed = steps.some(({ state }) => state === 'Failed')
  return (
    <section className="panel" aria-label="Deletion">
      <h2 className="panel__title">
        {failed ? `${name} is not deleted completely` : `Deleting ${name}`}
      </h2>
      <p className="field__hint">
        {failed
          ? 'What is done stays done. The rest continues when the failed step succeeds.'
          : 'You can leave this page. The deletion continues without it.'}
      </p>
      <ol className="deletion-steps">
        {steps.map((step) => (
          <li key={step.id}>
            <div>
              <p>{step.label}</p>
              {step.failure && <p className="field__hint">{step.failure}</p>}
            </div>
            <StatusBadge tone={states[step.state].tone}>{states[step.state].label}</StatusBadge>
            {step.state === 'Failed' && onRetry && (
              <Button disabled={busy} onClick={() => onRetry(step)}>
                Retry now
              </Button>
            )}
          </li>
        ))}
      </ol>
    </section>
  )
}
