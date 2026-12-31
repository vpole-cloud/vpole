// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from '../../types'
import type { ObservedPods } from '../operations/useObservedPods'

export type Stop = 'requested' | 'running' | 'checking' | 'unknown' | 'stopped'

/**
 * How far the stop of a deleted database is. The deployment only says that the cluster accepted it: the operator ends
 * the pods later, and only those of a healthy database. So the pods decide.
 */
export function stopOf(placement: ResourcePlacement, pods: ObservedPods): Stop {
  if (placement.observedGeneration < placement.desiredGeneration) return 'requested'
  if (pods.current)
    return pods.current.pods.length > 0 || pods.current.readyReplicas > 0 ? 'running' : 'stopped'
  return pods.error || pods.unavailableReason ? 'unknown' : 'checking'
}

export const unfinishedStop: Record<Stop, string | undefined> = {
  requested:
    'PostgreSQL is still stopping. While its cluster is disabled or cannot be reached, it can go on running.',
  running:
    'PostgreSQL is still stopping. It stops only while all its instances are healthy, so an instance with a problem keeps it running until it is healthy again or the database is erased.',
  checking: 'vPole is checking whether PostgreSQL has stopped.',
  unknown: 'vPole cannot see whether PostgreSQL has stopped, so it can still be running.',
  stopped: undefined,
}
