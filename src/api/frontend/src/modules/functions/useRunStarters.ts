// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { personNames } from '../audit/people'
import { useTenantPeople } from '../audit/useActivity'
import type { FunctionRun } from './types'

/** How to call the person who started a run; undefined for a planned one. */
export function useRunStarters(runs: readonly FunctionRun[]) {
  const actors = runs.flatMap(({ startedBy }) =>
    startedBy ? [{ actor: { kind: 'User' as const, ...startedBy } }] : [],
  )
  const people = useTenantPeople(actors.length ? undefined : [])
  const { person } = personNames(people, actors)
  return ({ startedBy }: FunctionRun) => (startedBy ? person(startedBy) : undefined)
}
