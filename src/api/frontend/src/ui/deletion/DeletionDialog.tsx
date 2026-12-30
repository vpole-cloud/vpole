// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useRef, useState, type ReactNode } from 'react'
import type { DeletionPlan } from '../../data/deletionPlan'
import { Button } from '../components'
import { useModalDialog } from '../useModalDialog'
import { confirmable, isBlocked } from './confirmable'
import { DeletionNameField, DeletionQuestion, type DeletionPlanRead } from './DeletionQuestion'
import { confirmText } from './deletionTexts'

/** Asks about the deletion of a resource of any kind, over the page of that resource. */
export function DeletionDialog({
  name,
  kind,
  read,
  busy = false,
  failure,
  onConfirm,
  onRefresh,
  onClose,
  children,
}: {
  name: string
  /** The resource in a sentence, such as "database". */
  kind: string
  read: DeletionPlanRead
  busy?: boolean
  failure?: string | null
  onConfirm: (plan: DeletionPlan) => void
  onRefresh: () => void
  onClose: () => void
  children?: ReactNode
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  const cancel = useRef<HTMLButtonElement>(null)
  const titleId = useId()
  const [typedName, setTypedName] = useState('')
  const close = () => {
    if (!busy) onClose()
  }
  useModalDialog(dialog, close, cancel)
  const plan = confirmable(read, typedName)
  return (
    <dialog
      className="ui-dialog deletion-dialog"
      ref={dialog}
      aria-labelledby={titleId}
      onCancel={(event) => {
        event.preventDefault()
        close()
      }}
    >
      <h2 id={titleId}>{isBlocked(read) ? `${name} cannot be deleted yet` : `Delete ${name}?`}</h2>
      <div
        className="deletion-dialog__content"
        tabIndex={0}
        role="region"
        aria-labelledby={titleId}
      >
        <DeletionQuestion read={read} failure={failure} onRetry={onRefresh}>
          {children}
        </DeletionQuestion>
      </div>
      <div className="deletion-dialog__name">
        <DeletionNameField read={read} value={typedName} onChange={setTypedName} />
      </div>
      <div className="ui-dialog__actions">
        <button className="button" ref={cancel} disabled={busy} onClick={close} type="button">
          {isBlocked(read) ? 'Close' : 'Cancel'}
        </button>
        {isBlocked(read) ? (
          <Button onClick={onRefresh}>Check again</Button>
        ) : (
          <Button variant="danger" disabled={busy || !plan} onClick={() => plan && onConfirm(plan)}>
            {busy
              ? 'Working…'
              : read.status === 'ready'
                ? confirmText(read.plan, kind)
                : `Delete ${kind}`}
          </Button>
        )}
      </div>
    </dialog>
  )
}
