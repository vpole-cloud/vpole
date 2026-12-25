// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import type { SecretMetadata, SecretProjection, SecretUsage } from './types'

/** What is known about bringing a Secret to one deployment, a resource or all of its resources. */
export type DeliveryState = 'missing' | 'failed' | 'retrying' | 'delivering' | 'delivered'

/** From the worst to the best: the state of several deployments is the worst one among them. */
const order: readonly DeliveryState[] = ['missing', 'failed', 'retrying', 'delivering', 'delivered']

/** All words for the delivery of a Secret. "Delivered" says that the cluster has it, not that an application read it. */
export const deliveryWords: Record<DeliveryState, { label: string; tone: StatusTone }> = {
  missing: { label: 'Values missing', tone: 'danger' },
  failed: { label: 'Delivery failed', tone: 'danger' },
  retrying: { label: 'Retrying', tone: 'info' },
  delivering: { label: 'Delivering', tone: 'info' },
  delivered: { label: 'Delivered', tone: 'done' },
}

/** The codes of `SecretProjectionTargetErrorCodes` and `SecretProjectionReconciler` in words. */
const failures: Record<string, { state: DeliveryState; reason: string }> = {
  TransportUnavailable: { state: 'retrying', reason: 'The cluster could not be reached' },
  TargetUnavailable: { state: 'retrying', reason: 'The cluster could not be reached' },
  NamespaceUnavailable: {
    state: 'retrying',
    reason: 'The namespace of the resource does not exist yet',
  },
  TargetDisabled: { state: 'failed', reason: 'The deployment target is disabled' },
  OwnershipConflict: {
    state: 'failed',
    reason: 'The cluster has another object with the same name, which vPole does not overwrite',
  },
  // It also covers a temporary error of the Kubernetes API, which the code does not tell apart.
  RequestRejected: { state: 'failed', reason: 'Kubernetes rejected the request' },
  DecryptionUnavailable: {
    state: 'failed',
    reason:
      'vPole could not decrypt the values. Ask a platform administrator to check the encryption keys',
  },
  VersionUnavailable: {
    state: 'failed',
    reason: 'The stored values of this version were not found',
  },
  SecretValuesMissing: { state: 'missing', reason: 'A value that the resource needs is missing' },
  // Ordinary races with another change of the Secret or of its copy; the next check settles them.
  DesiredStateChanged: { state: 'delivering', reason: '' },
  ConcurrentWrite: { state: 'delivering', reason: '' },
}
const failure = (code: string | null) =>
  Object.hasOwn(failures, code ?? '') ? failures[code!] : { state: 'failed' as const, reason: '' }

/** Why a delivery failed, as a sentence that ends with the code of the server. */
export function failureReason(code: string | null) {
  const { reason } = failure(code)
  return reason ? `${reason} (${code}).` : `${code ?? 'The reason is unknown'}.`
}

export interface Delivery {
  deploymentId: string
  state: DeliveryState
  /** The version in the cluster; null before the first delivery. */
  version: number | null
  /** Set only while the state is a failure. */
  failureCode: string | null
  projection?: SecretProjection
}

function delivery(
  deploymentId: string,
  projection: SecretProjection | undefined,
  currentVersion: number,
): Delivery {
  const version = projection?.appliedVersion ?? null
  const result = (state: DeliveryState): Delivery => ({
    deploymentId,
    state,
    version,
    failureCode: ['missing', 'failed', 'retrying'].includes(state)
      ? (projection?.failureCode ?? null)
      : null,
    projection,
  })
  // A result for another version says nothing about the current one.
  if (projection?.desiredVersion !== currentVersion) return result('delivering')
  switch (projection.health) {
    case 'Failed':
      return result(failure(projection.failureCode).state)
    case 'Deleted':
      return result('delivering')
    // The server checks an unchanged delivery every minute, and it is pending meanwhile.
    case 'Pending':
    case 'Ready':
      return result(version === currentVersion ? 'delivered' : 'delivering')
  }
}

const worst = (deliveries: readonly Delivery[]) =>
  order.find((state) => deliveries.some((item) => item.state === state))

/** A resource that may read the Secret. */
export interface SecretUser {
  binding: SecretUsage['binding']
  /** Empty for a resource without a deployment, and for one whose values vPole reads itself. */
  deliveries: Delivery[]
  state?: DeliveryState
}

/** vPole reads the values itself for these uses, so there is nothing to deliver to a cluster. */
export const readByPole = ({ usage }: SecretUsage['binding']) =>
  usage === 'Bootstrap' || usage === 'TelemetryExport'

/** Joins who may read a Secret with what happened in the clusters. */
export function secretUsers(
  usage: readonly SecretUsage[],
  projections: readonly SecretProjection[],
  currentVersion: number,
) {
  const expected = new Set(usage.flatMap((item) => item.affectedDeploymentIds))
  const users = usage.map(({ binding, affectedDeploymentIds }): SecretUser => {
    const deliveries = (readByPole(binding) ? [] : affectedDeploymentIds).map((id) =>
      delivery(
        id,
        projections.find((item) => item.resourceDeploymentId === id),
        currentVersion,
      ),
    )
    return { binding, deliveries, state: worst(deliveries) }
  })
  return {
    users,
    /** Copies in a cluster that no resource uses any more. */
    leftovers: projections.filter(
      (item) => item.health !== 'Deleted' && !expected.has(item.resourceDeploymentId),
    ),
  }
}

/** The one status of a Secret. Pass null for `users` while it is not known who uses it. */
export function secretStatus(
  { missingValueKeys }: Pick<SecretMetadata, 'missingValueKeys'>,
  users: readonly SecretUser[] | null,
): { state?: DeliveryState; label: string; tone: StatusTone } {
  const state = missingValueKeys?.length
    ? 'missing'
    : worst((users ?? []).flatMap((item) => item.deliveries))
  if (state) return { state, ...deliveryWords[state] }
  return {
    tone: 'neutral',
    label: !users ? 'Delivery unknown' : users.length ? 'In use' : 'Not used',
  }
}

/**
 * Keeps a failure while the server tries the same version again. It forgets the reason for that time, so
 * without this the status would change its word every minute.
 */
export const keepFailures = (
  before: readonly SecretProjection[],
  now: readonly SecretProjection[],
): SecretProjection[] =>
  now.map((item) => {
    if (item.health !== 'Pending') return item
    const failed = before.find(
      (old) =>
        old.resourceDeploymentId === item.resourceDeploymentId &&
        old.desiredVersion === item.desiredVersion &&
        old.health === 'Failed' &&
        failure(old.failureCode).state !== 'delivering',
    )
    return failed ? { ...item, health: 'Failed', failureCode: failed.failureCode } : item
  })

/**
 * What happened to the current version, in a sentence or two. `name` is the resource when the text stands
 * without it.
 */
export function deliveryText(
  { state, version, failureCode }: Delivery,
  currentVersion: number,
  name = '',
) {
  const older = version !== null && version !== currentVersion
  const has = older ? ` It has version ${version}.` : ''
  switch (state) {
    case 'delivered':
      return `Version ${currentVersion}`
    case 'delivering':
      return `Version ${currentVersion} is on its way.${has}`
    case 'missing':
      return `${name && `${name}: `}${failureReason(failureCode)}${has}`
    case 'failed':
    case 'retrying': {
      const reason = failureReason(failureCode)
      if (version === currentVersion)
        return `${name ? `${name} has version ${version}, but the` : 'The'} last check failed. ${reason}`
      const still = older ? ` It still has version ${version}.` : ''
      return `${
        name ? `${name} did not get version` : 'It did not get version'
      } ${currentVersion}. ${reason}${still}`
    }
  }
}

/** How the keys reach a resource: all of them, or some under other names. */
export function userKeys({ binding }: SecretUser) {
  const mappings = Object.entries(binding.keyMappings)
  return mappings.length
    ? mappings.map(([key, name]) => (key === name ? key : `${key} as ${name}`)).join(', ')
    : 'All keys'
}
