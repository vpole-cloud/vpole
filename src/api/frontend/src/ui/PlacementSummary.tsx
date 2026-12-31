// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from '../types'
import { deploymentStatus, observedStatus } from '../modules/operations/deploymentStatus'
import type { ObservedPods } from '../modules/operations/useObservedPods'
import { Button, Notice, StatusBadge } from './components'

/** The status of one deployment, the same for every resource kind. */
export function PlacementStatus({
  placement,
  observed = null,
}: {
  placement: ResourcePlacement
  /** The current observation of its pods, where the page has one. */
  observed?: ObservedPods['current']
}) {
  const { label, tone } = observedStatus(placement, observed)
  return (
    <StatusBadge data-testid="deployment-status" tone={tone}>
      {label}
    </StatusBadge>
  )
}

/**
 * Why a deployment fails and what happens next; nothing while it does not fail. Pass `onRetry` only when
 * the reader may retry: the button appears while the server would accept it.
 */
export function PlacementFailure({
  placement,
  onRetry,
  failure,
  newAttempt = 'Change the configuration to start a new attempt.',
  retryLabel = 'Retry now',
  busy = false,
}: {
  placement: ResourcePlacement
  onRetry?: () => void
  /** What failed and why, where the page has better words than the code. */
  failure?: string
  /** What the reader can do after a failure that vPole does not retry. */
  newAttempt?: string
  /** The action of `onRetry`, where the page has another retry beside it. */
  retryLabel?: string
  busy?: boolean
}) {
  const { kind, tone } = deploymentStatus(placement)
  if (kind === 'normal') return null
  if (kind === 'failed')
    return (
      <Notice tone="error">
        {failure ?? `Reconciliation failed: ${placement.failureCode}.`} vPole does not retry this
        failure.{' '}
        {placement.desiredOperation === 'Delete'
          ? 'The deletion has stopped. Ask a platform administrator to check the cluster.'
          : newAttempt}
      </Notice>
    )
  const persistent = tone === 'warning'
  return (
    <Notice tone={persistent ? 'warning' : 'info'}>
      The last attempt failed{placement.failureCode && `: ${placement.failureCode}`}.{' '}
      {placement.retryNotBeforeUtc
        ? `Next attempt after ${new Date(placement.retryNotBeforeUtc).toLocaleTimeString()}.`
        : 'The next attempt is in progress.'}{' '}
      Failed attempts in a row: {placement.failedAttempts}.
      {persistent &&
        ' vPole keeps trying, but the problem lasts. Check the configuration and the state of the cluster.'}
      {onRetry && placement.retryable && (
        <>
          {' '}
          <Button disabled={busy} onClick={onRetry}>
            {retryLabel}
          </Button>
        </>
      )}
    </Notice>
  )
}

/**
 * The one status of a resource on its page and in its list. The state of the resource itself is
 * ordinary while it is active, so it appears only when it says something else than the deployment. A
 * deployment without a problem is no news beside a deletion; a failure of it still is.
 */
export function ResourceStatus({
  lifecycle,
  placement,
  observed,
  stopsWhenDeleted = false,
  // It is "Creating" when the resource was deleted before its first deployment ended.
  stopping = (current) => ['Creating', 'Updating'].includes(deploymentStatus(current).label),
}: {
  lifecycle: string
  placement: ResourcePlacement | null
  observed?: ObservedPods['current']
  /** A deleted resource of this kind ends its pods and keeps only its data. */
  stopsWhenDeleted?: boolean
  /** Whether a deleted resource still stops, where its deployment says it in another way. */
  stopping?: (placement: ResourcePlacement) => boolean
}) {
  const settled =
    placement && ['done', 'success'].includes(observedStatus(placement, observed ?? null).tone)
  const deleted = ['Deleting', 'Deleted', 'Purging'].includes(lifecycle)
  return (
    <span className="resource-status">
      {lifecycle !== 'Active' &&
        (!placement || lifecycle !== deploymentStatus(placement).label) && (
          <StatusBadge>{lifecycle}</StatusBadge>
        )}
      {placement ? (
        stopsWhenDeleted && deleted && stopping(placement) ? (
          <StatusBadge data-testid="deployment-status" tone="info">
            Stopping
          </StatusBadge>
        ) : (
          !(deleted && settled) && <PlacementStatus placement={placement} observed={observed} />
        )
      ) : (
        <StatusBadge>Deployment unavailable</StatusBadge>
      )}
    </span>
  )
}

export function PlacementSummary({
  placement,
  onRetry,
  busy,
}: {
  placement: ResourcePlacement
  /** See `PlacementFailure`. */
  onRetry?: () => void
  busy?: boolean
}) {
  // The server's own word appears only where it adds the step of the work. Beside "Retrying" it would
  // name the failure of the last attempt, which reads as a second status; `PlacementFailure` explains that.
  const step =
    deploymentStatus(placement).kind === 'normal' &&
    ['WaitingForRuntimeCell', 'Pending', 'Reconciling'].includes(placement.status)
  return (
    <section className="panel">
      <div className="panel__header">
        <h2 className="panel__title">Deployment</h2>
      </div>
      <dl className="web-service-facts">
        {step && (
          <div>
            <dt>Last recorded server state</dt>
            <dd>{placement.status}</dd>
          </div>
        )}
        <div>
          <dt>Compute</dt>
          <dd>
            {placement.compute.displayName} · {placement.compute.requests.cpuMillis} mCPU ·{' '}
            {placement.compute.requests.memoryMi} MiB requested
          </dd>
        </div>
        <div>
          <dt>Generation</dt>
          <dd>
            {placement.observedGeneration} observed / {placement.desiredGeneration} desired
          </dd>
        </div>
        <div>
          <dt>Operation</dt>
          <dd>{placement.desiredOperation}</dd>
        </div>
        {placement.endpoints.map((endpoint) => (
          <div key={`${endpoint.kind}:${endpoint.host}:${endpoint.port}`}>
            <dt>{endpoint.kind} endpoint</dt>
            <dd>
              <code>
                {endpoint.host}:{endpoint.port}
              </code>
            </dd>
          </div>
        ))}
      </dl>
      <PlacementFailure placement={placement} onRetry={onRetry} busy={busy} />
      <p className="field__hint">
        Deployed means that the configuration was applied. It does not confirm that the database
        accepts application connections.
      </p>
    </section>
  )
}
