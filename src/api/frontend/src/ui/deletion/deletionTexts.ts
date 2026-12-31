// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ConnectionSuspension } from '../../data/resourceDeletion'

const moment = new Intl.DateTimeFormat('en-GB', { dateStyle: 'long', timeStyle: 'short' })
export const momentText = (at: string | number) => moment.format(new Date(at))

const units = [
  ['day', 86_400],
  ['hour', 3_600],
  ['minute', 60],
] as const

/** How long something is kept, in the largest unit that says it exactly. */
export function periodText(seconds: number) {
  const [unit, size] = units.find(([, size]) => seconds >= size && seconds % size === 0) ?? [
    'second',
    1,
  ]
  const count = seconds / size
  return `${count} ${unit}${count === 1 ? '' : 's'}`
}

/** Why a connection is suspended, for somebody who may read both of its ends. */
export function suspensionText(suspension: ConnectionSuspension | null | undefined) {
  // It opens only when both ends are back, so the earlier date is the last chance.
  const until = [suspension?.sourceRestorableUntilUtc, suspension?.destinationRestorableUntilUtc]
    .filter((date) => date != null)
    .sort()[0]
  return until
    ? `The resource is deleted. The connection opens again when the resource is restored, until ${momentText(until)}.`
    : 'The resource is restored. vPole opens the connection again by itself.'
}
