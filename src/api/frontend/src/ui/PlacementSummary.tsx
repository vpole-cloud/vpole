// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from '../types'
import { Notice, StatusBadge } from './components'

function PlacementStatus({ placement }: { placement: ResourcePlacement }) {
  const current = placement.desiredGeneration === placement.observedGeneration
  return (
    <StatusBadge
      tone={
        placement.failureCode
          ? 'danger'
          : placement.status === 'Applied' && current
            ? 'success'
            : 'info'
      }
    >
      {placement.status}
    </StatusBadge>
  )
}

/**
 * The one status of a resource on its page and in its list. The state of the resource itself is
 * ordinary while it is active, so it appears only when it says something else than the deployment.
 */
export function ResourceStatus({
  lifecycle,
  placement,
}: {
  lifecycle: 'Prepared' | 'Active' | 'Deleting'
  placement: ResourcePlacement
}) {
  return (
    <span className="resource-status">
      {lifecycle !== 'Active' && lifecycle !== placement.status && (
        <StatusBadge>{lifecycle}</StatusBadge>
      )}
      <PlacementStatus placement={placement} />
    </span>
  )
}

export function PlacementSummary({
  placement,
  targetName,
  statusInHeading = false,
}: {
  placement: ResourcePlacement
  targetName?: string
  /** The page already shows `ResourceStatus` beside the name of the resource. */
  statusInHeading?: boolean
}) {
  return (
    <section className="panel">
      <div className="panel__header">
        <h2 className="panel__title">Deployment</h2>
        {!statusInHeading && <PlacementStatus placement={placement} />}
      </div>
      <dl className="web-service-facts">
        <div>
          <dt>Target</dt>
          <dd>{targetName ?? placement.deploymentTargetId}</dd>
        </div>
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
      {placement.failureCode && (
        <Notice tone="error">Reconciliation failed: {placement.failureCode}</Notice>
      )}
      <p className="field__hint">
        Applied reports workload reconciliation. It does not confirm that the database accepts
        application connections.
      </p>
    </section>
  )
}
