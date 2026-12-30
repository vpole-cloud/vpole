// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useNow } from '../../hooks/useNow'
import { Button, ConfirmationDialog, Notice } from '../components'
import { listed, momentText } from './deletionTexts'
import './deletion.css'

const day = 86_400_000

/** A deleted resource whose data is still there: until when, and what can be done with it. */
export function KeptResource({
  name,
  kind,
  deletedAtUtc,
  keptUntilUtc,
  comesBack,
  lastBackup,
  stillRunning,
  restoreFirst,
  erasedToo = [],
  failure,
  busy = false,
  onRestore,
  onErase,
}: {
  name: string
  /** The resource in a sentence, such as "database". */
  kind: string
  deletedAtUtc: string
  keptUntilUtc: string
  /** What a restore brings back, as the end of a sentence. */
  comesBack: string
  /** The end of a sentence about the newest backup; null for a kind without backups. */
  lastBackup: string | null
  /** Why its instances still run although nobody can reach it. */
  stillRunning?: string | null
  /** The deleted resource that this one cannot run without. Until it is back, nothing can be restored here. */
  restoreFirst?: { name: string; href: string } | null
  /** Deleted resources that cannot exist without this one, so they are erased with it. */
  erasedToo?: { name: string; href: string }[]
  /** Why the restore or the erasure was refused. */
  failure?: string | null
  busy?: boolean
  /** Missing for a reader who may not do it. */
  onRestore?: () => void
  onErase?: () => void
}) {
  const now = useNow()
  const [erasing, setErasing] = useState(false)
  const all = [name, ...erasedToo.map((other) => other.name)]
  const alone = all.length === 1
  const left = Math.max(0, Math.ceil((Date.parse(keptUntilUtc) - now) / day))
  return (
    <section className="panel kept-resource" aria-label="Deleted">
      <div>
        <h2 className="panel__title">
          Kept until {momentText(keptUntilUtc)}, {left} {left === 1 ? 'day' : 'days'} left
        </h2>
        <p>
          {name} was deleted on {momentText(deletedAtUtc)}. Nobody can reach it. After the date
          above its data is erased for good.
        </p>
        <p>A restore brings back {comesBack}.</p>
        {restoreFirst && (
          <Notice tone="warning" announce={false}>
            {name} keeps its metadata in {restoreFirst.name}, which is deleted too.{' '}
            <a href={restoreFirst.href}>Restore {restoreFirst.name} first</a>
          </Notice>
        )}
        {erasedToo.map((other) => (
          <p key={other.name}>
            <a href={other.href}>{other.name}</a> keeps its metadata here and is deleted too. After
            this {kind} is restored, {other.name} can be restored on its own page.
          </p>
        ))}
        {stillRunning && (
          <Notice tone="warning" announce={false}>
            {stillRunning}
          </Notice>
        )}
        {failure && <Notice tone="error">{failure}</Notice>}
      </div>
      {(onRestore || onErase) && (
        <div className="row-actions">
          {onRestore && !restoreFirst && (
            <Button variant="primary" disabled={busy} onClick={onRestore}>
              Restore {kind}
            </Button>
          )}
          {onErase && (
            <Button variant="danger" disabled={busy} onClick={() => setErasing(true)}>
              Erase now
            </Button>
          )}
        </div>
      )}
      {erasing && onErase && (
        <ConfirmationDialog
          title={`Erase ${listed(all)} now?`}
          confirmLabel={
            alone
              ? 'Erase for good'
              : `Erase ${all.length === 2 ? 'both' : `all ${all.length}`} for good`
          }
          busy={busy}
          onCancel={() => setErasing(false)}
          onConfirm={() => {
            setErasing(false)
            onErase()
          }}
        >
          <p>
            {alone ? 'Its' : 'Their'} data is erased now instead of on {momentText(keptUntilUtc)}.
            Nobody can undo this. The {alone ? 'name' : 'names'} and the storage become free.
          </p>
          {!alone && (
            <p>
              {listed(all.slice(1))} cannot exist without {name}.
            </p>
          )}
          {lastBackup && <p>{lastBackup}</p>}
        </ConfirmationDialog>
      )}
    </section>
  )
}
