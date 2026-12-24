// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from './types'

/**
 * From this many failed attempts in a row the console warns, about ten minutes after the first failure.
 * Fewer would warn during a healthy first deployment: some providers report waiting for pods as a
 * failure that Pole retries.
 */
export const persistentFailures = 5

type Placement = Pick<
  ResourcePlacement,
  | 'status'
  | 'desiredGeneration'
  | 'observedGeneration'
  | 'failureCode'
  | 'failedAttempts'
  | 'retryable'
>

export interface DeploymentStatus {
  kind: 'normal' | 'retrying' | 'failed'
  label: string
  tone: 'info' | 'success' | 'warning' | 'danger'
}

/**
 * The one status of a deployment for every resource kind. "Retrying" lasts from the first failed attempt
 * until one succeeds, also while the next attempt waits or runs, so the status does not jump. Red is only
 * for a failure that Pole does not retry. The totals of the server use the same rule.
 */
export function deploymentStatus(placement: Placement): DeploymentStatus {
  const stopped = placement.status === 'Failed' || placement.status === 'DeleteFailed'
  if (stopped && !placement.retryable)
    return {
      kind: 'failed',
      label: placement.status === 'Failed' ? 'Failed' : 'Deletion failed',
      tone: 'danger',
    }
  if (placement.failedAttempts > 0)
    return {
      kind: 'retrying',
      label: 'Retrying',
      tone: placement.failedAttempts >= persistentFailures ? 'warning' : 'info',
    }
  return {
    kind: 'normal',
    label: placement.status,
    tone:
      placement.status === 'Applied' && placement.desiredGeneration === placement.observedGeneration
        ? 'success'
        : 'info',
  }
}

/** Whether the server may change this placement soon without another request of the user. */
export const isUnsettled = (placement: Placement) =>
  !['Prepared', 'Applied', 'Deleted'].includes(placement.status) &&
  deploymentStatus(placement).kind !== 'failed'
