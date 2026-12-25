// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PostgresReplicationMode } from './types'

export type Reliability = 'One' | 'High' | 'Custom'
export interface ReliabilityValues {
  instances: number
  replicationMode: PostgresReplicationMode
}

export const reliabilityValues: Record<Exclude<Reliability, 'Custom'>, ReliabilityValues> = {
  One: { instances: 1, replicationMode: 'Asynchronous' },
  High: { instances: 3, replicationMode: 'SynchronousHa' },
}

/** The API knows only the two values; the choice is derived from them and never stored. */
export function reliabilityOf({ instances, replicationMode }: ReliabilityValues): Reliability {
  const matches = (choice: 'One' | 'High') =>
    reliabilityValues[choice].instances === instances &&
    reliabilityValues[choice].replicationMode === replicationMode
  return matches('One') ? 'One' : matches('High') ? 'High' : 'Custom'
}
