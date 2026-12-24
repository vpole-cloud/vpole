// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { LoadStatus } from '../api/types'

/** What stands between the user and one required choice of a create form. */
export type Requirement =
  /** Something is selected, or there is something to select. */
  | { kind: 'ready' }
  /** An earlier choice decides what is offered here, and it is not made yet. */
  | { kind: 'waiting' }
  | { kind: 'loading' }
  | { kind: 'failed'; error: string }
  /** The selected item is no longer offered, but others are. */
  | { kind: 'gone' }
  /**
   * There is nothing to select. `elsewhere` names the deployment targets that do offer something. It is
   * empty when no target does, and absent when only the selected target is known.
   */
  | { kind: 'missing'; elsewhere?: string[] }

interface Choices {
  status: LoadStatus
  error: string
  isCurrent: boolean
  resource: unknown
}

/**
 * The state of one choice. A failed load is never a missing requirement: without a healthy current
 * answer nothing is known about what exists.
 */
export const requirement = (
  query: Choices,
  items: readonly { id: string }[],
  selected: string,
): Requirement =>
  query.error || query.status === 'error'
    ? { kind: 'failed', error: query.error }
    : !query.isCurrent || query.resource === null
      ? { kind: 'loading' }
      : !items.length
        ? { kind: 'missing' }
        : selected && !items.some((item) => item.id === selected)
          ? { kind: 'gone' }
          : { kind: 'ready' }

/** Whether the form cannot be submitted yet for a reason the user cannot solve by choosing. */
export const isBlocking = ({ kind }: Requirement) =>
  kind === 'missing' || kind === 'failed' || kind === 'loading'
