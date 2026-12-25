// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useNow } from '../../hooks/useNow'
import { useRuntimeObservation } from './useRuntimeSnapshot'
import type { ResourcePlacement, WorkloadObservation } from './types'

type Observed = Extract<WorkloadObservation, { kind: 'Observed' }>

/** An observation older than this says nothing about the present. */
const staleAfter = 45000

/**
 * What the pods of one deployment were last seen to do. Every reader of the same deployment shares one
 * read. `current` is the observation that a status may rely on: it belongs to this revision and is fresh.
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
  const now = useNow(active)
  const result = details.resource
  const fresh =
    result &&
    details.snapshotCurrent &&
    result.deploymentId === placement.deploymentId &&
    result.deploymentRevision === (placement.deploymentRevision ?? 1) &&
    result.desiredGeneration === placement.desiredGeneration
  const value = fresh ? result.observation : null
  const stale =
    // The error of the last read stays while the next one runs, so the status does not jump.
    Boolean(details.error) ||
    !fresh ||
    Boolean(result && now - Date.parse(result.checkedAtUtc) > staleAfter)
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
