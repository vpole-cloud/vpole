// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useNow } from '../../hooks/useNow'
import { Button, ConfirmationDialog } from '../components'
import { momentText } from './deletionTexts'
import './deletion.css'

const day = 86_400_000

/** A deleted resource whose data is still there: until when, and what can be done with it. */
export function KeptResource({
  name,
  kind,
  deletedAtUtc,
  keptUntilUtc,
  comesBack,
  unfinished,
  busy = false,
  onRestore,
  onErase,
}: {
  name: string
  /** The resource in a sentence, such as "bucket". */
  kind: string
  deletedAtUtc: string
  keptUntilUtc: string
  /** What a restore brings back, as the end of a sentence. */
  comesBack: string
  /** A sentence about something that is not finished yet. */
  unfinished?: string
  busy?: boolean
  /** Missing for a reader who may not do it. */
  onRestore?: () => void
  /** Opens the question; `EraseQuestion` asks it. */
  onErase?: () => void
}) {
  const now = useNow()
  const left = Math.max(1, Math.ceil((Date.parse(keptUntilUtc) - now) / day))
  return (
    <section className="panel kept-resource" aria-label="Deleted">
      <div>
        <h2 className="panel__title">
          Kept until {momentText(keptUntilUtc)}, {left} {left === 1 ? 'day' : 'days'} left
        </h2>
        <p>
          {name} was deleted on {momentText(deletedAtUtc)}. {!unfinished && 'Nobody can reach it. '}
          After the date above its data is erased for good.
        </p>
        {onRestore && <p>A restore brings back {comesBack}.</p>}
        {unfinished && <p>{unfinished}</p>}
      </div>
      {(onRestore || onErase) && (
        <div className="row-actions">
          {onRestore && (
            <Button variant="primary" disabled={busy} onClick={onRestore}>
              Restore {kind}
            </Button>
          )}
          {onErase && (
            <Button variant="danger" disabled={busy} onClick={onErase}>
              Erase now
            </Button>
          )}
        </div>
      )}
    </section>
  )
}

/** Asks before the data of a deleted resource is erased early. */
export function EraseQuestion({
  name,
  keptUntilUtc,
  erasedWithIt,
  busy,
  failure,
  onCancel,
  onConfirm,
}: {
  name: string
  keptUntilUtc: string
  /** A sentence about what else goes. */
  erasedWithIt?: string
  busy: boolean
  failure: string | null
  onCancel: () => void
  onConfirm: () => void
}) {
  return (
    <ConfirmationDialog
      title={`Erase ${name} now?`}
      confirmLabel="Erase for good"
      busy={busy}
      failure={failure}
      onCancel={onCancel}
      onConfirm={onConfirm}
    >
      <p>
        Its data is erased now instead of on {momentText(keptUntilUtc)}. Nobody can undo this. The
        name and the storage become free.
      </p>
      {erasedWithIt && <p>{erasedWithIt}</p>}
    </ConfirmationDialog>
  )
}
