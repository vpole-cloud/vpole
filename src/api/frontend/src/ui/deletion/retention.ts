// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** What the server says about the deletion of a resource that keeps its data for a while. */
export interface Deletable {
  lifecycle: string
  /** When it was deleted; the server says it together with the deadline. */
  deletionRequestedAtUtc?: string | null
  deletionDeadlineUtc?: string | null
}

/** Until when a deleted resource can be restored; null when it is not deleted or the time is over. */
export const restorableUntil = ({ lifecycle, deletionDeadlineUtc }: Deletable, now: number) =>
  lifecycle === 'Deleting' && deletionDeadlineUtc && Date.parse(deletionDeadlineUtc) > now
    ? deletionDeadlineUtc
    : null

export const isDeleted = ({ lifecycle }: Deletable) =>
  lifecycle === 'Deleting' || lifecycle === 'Purging'

/** The word for the state. The server says "Deleting" from the request until the data is gone. */
export const lifecycleLabel = (item: Deletable, now: number) =>
  restorableUntil(item, now)
    ? 'Deleted'
    : item.lifecycle === 'Purging'
      ? 'Deleting'
      : item.lifecycle
