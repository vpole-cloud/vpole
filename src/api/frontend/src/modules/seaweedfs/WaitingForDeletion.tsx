// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useNow } from '../../hooks/useNow'
import { Button, Notice } from '../../ui/components'
import { restorableUntil } from './deletion'
import type { SeaweedFSLifecycle } from './types'

/** Says how long a deleted instance or bucket can still be restored, and offers it. */
export function WaitingForDeletion({
  what,
  item,
  busy,
  onRestore,
}: {
  /** The resource in a sentence, such as "bucket". */
  what: string
  item: { lifecycle: SeaweedFSLifecycle; deletionDeadlineUtc?: string | null }
  busy: boolean
  /** Missing for a reader who may not restore. */
  onRestore?: () => void
}) {
  const now = useNow()
  if (item.lifecycle !== 'Deleting' && item.lifecycle !== 'Purging') return null
  const deadline = restorableUntil(item, now)
  if (!deadline)
    return (
      <Notice>
        The time to restore this {what} is over. vPole is removing its data, and its name becomes
        free after that.
      </Notice>
    )
  return (
    <Notice>
      This {what} was deleted, and nobody can reach it. Its data is kept until{' '}
      <strong>{new Date(deadline).toLocaleString()}</strong> and is then removed for good.{' '}
      {onRestore ? (
        <Button disabled={busy} onClick={onRestore}>
          Restore {what}
        </Button>
      ) : (
        `Somebody who may change it can restore the ${what} until then.`
      )}
    </Notice>
  )
}
