// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useRuntimeObservation } from './useRuntimeSnapshot'
import type { ResourcePlacement, WorkloadObservation } from './types'

type Observed = Extract<WorkloadObservation, { kind: 'Observed' }>

/**
 * What the pods of one deployment were last seen to do. Every reader of the same deployment shares one
 * read. `current` is the observation that a status may show: it belongs to this revision, and no read
 * failed since. After a hint it stays until the next answer, so do not let it decide an action.
 */
export function useObservedPods({
  placement,
  resourceType,
  active = true,
}: {
  placement: ResourcePlacement
  resourceType?: string
  active?: boolean
}) {
  const details = useRuntimeObservation({ placement, active, resourceType })
  const result = details.resource
  const own =
    result &&
    !details.error &&
    result.deploymentId === placement.deploymentId &&
    result.deploymentRevision === (placement.deploymentRevision ?? 1) &&
    result.desiredGeneration === placement.desiredGeneration
  const value = own ? result.observation : null
  const stale = !own || !details.presentable
  const observed: Observed | null = value?.kind === 'Observed' ? value : null
  return {
    /** The last answer, also when it is stale or belongs to an earlier revision. */
    result,
    observed,
    unavailableReason: value?.kind === 'Unavailable' ? value.reason : null,
    stale,
    current: stale ? null : observed,
    status: details.status,
    error: details.error,
    refresh: details.refresh,
  }
}

export type ObservedPods = ReturnType<typeof useObservedPods>
