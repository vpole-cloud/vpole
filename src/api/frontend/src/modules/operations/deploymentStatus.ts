// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import type {
  ObservedWorkloadPod,
  ResourceDeploymentOperation,
  ResourcePlacement,
  WorkloadObservation,
} from './types'

/**
 * From this many failed attempts in a row the console warns, about ten minutes after the first failure.
 * Fewer would warn during a healthy first deployment: some providers report waiting for pods as a
 * failure that vPole retries.
 */
export const persistentFailures = 5

type Placement = Pick<
  ResourcePlacement,
  | 'desiredOperation'
  | 'status'
  | 'desiredGeneration'
  | 'observedGeneration'
  | 'failedAttempts'
  | 'retryable'
>

export interface DeploymentStatus {
  kind: 'normal' | 'retrying' | 'failed'
  label: string
  tone: StatusTone
}

/**
 * The one status of a deployment for every resource kind, and all of its words. "Retrying" lasts from the
 * first failed attempt until one succeeds, also while the next attempt waits or runs, so the status does not
 * jump. A failure that vPole does not retry is the only one in the color of attention. The totals of the
 * server use the same rule. "Deployed" says nothing about the pods; `observedStatus` adds what they do.
 */
export function deploymentStatus(placement: Placement): DeploymentStatus {
  const { status, desiredOperation, desiredGeneration, observedGeneration } = placement
  if ((status === 'Failed' || status === 'DeleteFailed') && !placement.retryable)
    return {
      kind: 'failed',
      label: status === 'Failed' ? 'Failed' : 'Deletion failed',
      tone: 'danger',
    }
  if (placement.failedAttempts > 0)
    return {
      kind: 'retrying',
      label: 'Retrying',
      tone: placement.failedAttempts >= persistentFailures ? 'warning' : 'info',
    }
  if (status === 'Deleted') return { kind: 'normal', label: 'Deleted', tone: 'neutral' }
  // A deletion requested during another attempt waits for it, so the status does not say it yet.
  if (desiredOperation === 'Delete') return { kind: 'normal', label: 'Deleting', tone: 'info' }
  if (status === 'Prepared') return { kind: 'normal', label: 'Prepared', tone: 'neutral' }
  // The server observes a generation when it finished deploying it, so none means the first time. It also
  // checks an unchanged deployment from time to time; that check is pending or runs like a change.
  if (observedGeneration === 0) return { kind: 'normal', label: 'Creating', tone: 'info' }
  if (observedGeneration < desiredGeneration)
    return { kind: 'normal', label: 'Updating', tone: 'info' }
  return { kind: 'normal', label: 'Deployed', tone: 'done' }
}

/** vPole reports it for a pod that waits for its network policy, which is a normal part of its start. */
export const waitingForNetworkPolicy = 'WaitingForNetworkPolicy'

/** What is reported for a pod that starts normally. `Other` hides an unknown word, so it proves no error. */
const ordinaryReasons = [
  waitingForNetworkPolicy,
  'ContainerCreating',
  'PodInitializing',
  'ContainersNotReady',
  'Completed',
  'Other',
]
/** Why a pod is not ready, when that is an error and not a start that takes its time. */
export const podErrors = (pod: Pick<ObservedWorkloadPod, 'ready' | 'reasons'>) =>
  pod.ready ? [] : pod.reasons.filter((reason) => !ordinaryReasons.includes(reason))

type Observed = Extract<WorkloadObservation, { kind: 'Observed' }>

function podsStatus({ ready, pods }: Observed): DeploymentStatus {
  if (ready) return { kind: 'normal', label: 'Ready', tone: 'success' }
  return pods.some((pod) => podErrors(pod).length)
    ? { kind: 'normal', label: 'Not ready', tone: 'danger' }
    : { kind: 'normal', label: 'Starting', tone: 'info' }
}

/**
 * The status of a deployment whose pods are observed. Pass only a current observation: without one the
 * status stays "Deployed". The pods say something only after the wanted configuration was deployed.
 */
export function observedStatus(placement: Placement, observed: Observed | null): DeploymentStatus {
  const status = deploymentStatus(placement)
  return observed && status.label === 'Deployed' ? podsStatus(observed) : status
}

/** The words of an operation's phase, for the operations and for their totals. */
export const operationPhases: Record<ResourceDeploymentOperation['phase'], string> = {
  // The server counts a prepared deployment as waiting.
  Prepared: 'Waiting',
  Waiting: 'Waiting',
  Accepted: 'Accepted',
  Running: 'Running',
  Applied: 'Deployed',
  Failed: 'Failed',
  Deleted: 'Deleted',
}

/** The status of the current operation of a deployment, in the words that its total has. */
export function operationStatus({
  phase,
  deployment,
}: Pick<ResourceDeploymentOperation, 'phase' | 'deployment'>): Omit<DeploymentStatus, 'kind'> {
  const { kind, label, tone } = deploymentStatus(deployment.placement)
  if (kind === 'retrying') return { label, tone }
  if (kind === 'failed') return { label: operationPhases.Failed, tone }
  return {
    label: operationPhases[phase],
    tone: phase === 'Applied' ? 'done' : phase === 'Deleted' ? 'neutral' : 'info',
  }
}

/** Whether the server may change this placement soon without another request of the user. */
export const isUnsettled = (placement: Placement) =>
  !['Prepared', 'Applied', 'Deleted'].includes(placement.status) &&
  deploymentStatus(placement).kind !== 'failed'
