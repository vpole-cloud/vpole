// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { gitOpsSourceResourceType } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { personNames } from '../audit/people'
import { actorName } from '../audit/sentences'
import { useTenantPeople } from '../audit/useActivity'
import type { ChangeActor, WebServiceChange } from './changeTypes'

/** How to call the people who made these changes. */
export function useChangeActors(changes: readonly WebServiceChange[]) {
  const { navigation, resourceTypes } = useAppServices()
  const named = changes.some(({ actor }) => actor?.kind === 'User')
  const people = useTenantPeople(named ? undefined : [])
  const actors = changes.flatMap(({ actor }) =>
    actor?.kind === 'User' ? [{ actor: { ...actor } }] : [],
  )
  const words = { resourceTypes, ...personNames(people, actors) }
  return (actor: ChangeActor | null) => {
    if (!actor) return null
    const name = actorName(
      actor.kind === 'Automation' ? { ...actor, requestedBy: null } : actor,
      words,
    )
    return actor.kind === 'Automation' &&
      actor.sourceType === gitOpsSourceResourceType &&
      actor.runId ? (
      <a href={navigation.href('gitops', actor.sourceId, 'runs', actor.runId)}>{name}</a>
    ) : (
      name
    )
  }
}
