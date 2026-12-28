// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { SeaweedFSLifecycle } from './types'

interface Deletable {
  lifecycle: SeaweedFSLifecycle
  deletionDeadlineUtc?: string | null
}

/** Until when a deleted instance or bucket can be restored; null when it is not deleted or the time is over. */
export const restorableUntil = ({ lifecycle, deletionDeadlineUtc }: Deletable, now: number) =>
  lifecycle === 'Deleting' && deletionDeadlineUtc && Date.parse(deletionDeadlineUtc) > now
    ? deletionDeadlineUtc
    : null

/** The word for the state. The server says "Deleting" from the request until the data is gone. */
export const lifecycleLabel = (item: Deletable, now: number) =>
  restorableUntil(item, now)
    ? 'Deleted'
    : item.lifecycle === 'Purging'
      ? 'Deleting'
      : item.lifecycle
