// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type ReactNode } from 'react'
import type { DeletionPlan } from '../../data/deletionPlan'
import { useNow } from '../../hooks/useNow'
import { Button } from '../components'
import { PageHeader } from '../ResourcePage'
import { confirmable, isBlocked } from './confirmable'
import { DeletionNameField, DeletionQuestion, type DeletionPlanRead } from './DeletionQuestion'
import { confirmText, dayText } from './deletionTexts'

/** The same question as `DeletionDialog` on a page with an address of its own. */
export function DeletionPage({
  name,
  kind,
  parent,
  read,
  busy = false,
  failure,
  onConfirm,
  onRefresh,
  onClose,
  children,
}: {
  name: string
  kind: string
  /** The page of the resource. */
  parent: { label: string; href: string }
  read: DeletionPlanRead
  busy?: boolean
  failure?: string | null
  onConfirm: (plan: DeletionPlan) => void
  onRefresh: () => void
  onClose: () => void
  children?: ReactNode
}) {
  const now = useNow()
  const [typedName, setTypedName] = useState('')
  const confirmed = confirmable(read, typedName)
  const plan = read.status === 'ready' ? read.plan : null
  const stays = plan ? plan.disconnections.visible.length + plan.disconnections.hiddenCount : 0
  return (
    <div className="page">
      <PageHeader
        parent={parent}
        title={isBlocked(read) ? `${name} cannot be deleted yet` : `Delete ${name}`}
      />
      <div className="create-layout">
        <section className="panel" aria-label="Plan">
          <DeletionQuestion read={read} failure={failure} onRetry={onRefresh}>
            {children}
          </DeletionQuestion>
        </section>
        <section className="panel create-layout__summary" aria-label="Summary">
          <h2 className="panel__title">Summary</h2>
          {plan && (
            <dl className="create-summary">
              <div>
                <dt>Deleted</dt>
                <dd>
                  {plan.deletions.length} {plan.deletions.length === 1 ? 'resource' : 'resources'}
                </dd>
              </div>
              <div>
                <dt>Disconnected</dt>
                <dd>{stays || 'Nothing uses it'}</dd>
              </div>
              <div>
                <dt>Can be restored</dt>
                <dd>
                  {plan.deletions.some(({ data }) => data === 'Kept')
                    ? `Until ${dayText(now + plan.keptForDays * 86_400_000)}`
                    : 'No'}
                </dd>
              </div>
            </dl>
          )}
          <DeletionNameField read={read} value={typedName} onChange={setTypedName} />
          <div className="create-layout__actions">
            {isBlocked(read) ? (
              <Button onClick={onRefresh}>Check again</Button>
            ) : (
              <Button
                variant="danger"
                disabled={busy || !confirmed}
                onClick={() => confirmed && onConfirm(confirmed)}
              >
                {busy ? 'Working…' : plan ? confirmText(plan, kind) : `Delete ${kind}`}
              </Button>
            )}
            <Button disabled={busy} onClick={onClose}>
              {isBlocked(read) ? 'Close' : 'Cancel'}
            </Button>
          </div>
        </section>
      </div>
    </div>
  )
}
