// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useNow } from '../../hooks/useNow'
import { Notice } from '../../ui/components'
import { KeptResource } from '../../ui/deletion/KeptResource'
import { restorableUntil } from './deletion'
import type { SeaweedFSBucket, SeaweedFSInstance } from './types'

/** Says how long a deleted instance or bucket is kept, and offers to restore or erase it until then. */
export function WaitingForDeletion({
  what,
  item,
  ...kept
}: {
  /** The resource in a sentence, such as "bucket". */
  what: string
  item: SeaweedFSInstance | SeaweedFSBucket
  /** What a restore brings back, as the end of a sentence. */
  comesBack: string
  busy: boolean
  /** Missing for a reader who may not restore. */
  onRestore?: () => void
  /** Missing for a reader who may not delete. */
  onErase?: () => void
}) {
  const now = useNow(true, item.revision)
  if (item.lifecycle !== 'Deleting' && item.lifecycle !== 'Purging') return null
  const deadline = restorableUntil(item, now)
  if (!deadline)
    return (
      <Notice>
        The time to restore this {what} is over. vPole is erasing its data, and its name becomes
        free after that.
      </Notice>
    )
  return (
    <KeptResource
      name={item.name}
      kind={what}
      // The server says both dates of a deletion.
      deletedAtUtc={item.deletionRequestedAtUtc!}
      keptUntilUtc={deadline}
      {...kept}
    />
  )
}
