// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { deploymentStatus, observedStatus } from '../modules/operations/deploymentStatus'
import { useObservedPods, type ObservedPods } from '../modules/operations/useObservedPods'
import type { ResourcePlacement } from '../types'
import { Button, DataTable, Notice, StatusBadge } from './components'
import { observationProblem, workloadReason } from './workloadReasons'

export function ResourceHealth({
  placements,
  active,
  resourceType,
}: {
  placements: ResourcePlacement[]
  active: boolean
  resourceType?: string
}) {
  return (
    <section className="resource-health" aria-label="Observed resource health">
      <h2 className="panel__title">Runtime readiness</h2>
      <p className="field__hint">
        Observed pod readiness is separate from reconciliation and application connectivity.
      </p>
      {placements.length === 0 && <Notice>No current deployment is known.</Notice>}
      {active &&
        placements.map((placement) => (
          <ResourceHealthTarget
            key={placement.deploymentId}
            placement={placement}
            active={active}
            resourceType={resourceType}
          />
        ))}
    </section>
  )
}

export function ResourceHealthTarget({
  placement,
  active,
  resourceType,
  live = false,
}: {
  placement: ResourcePlacement
  active: boolean
  resourceType?: string
  /** For a page that updates itself: no refresh button, and the words of the status beside the name. */
  live?: boolean
}) {
  const pods = useObservedPods({ placement, active, resourceType })
  const { result, observed, stale } = pods
  const words = live && pods.current ? observedStatus(placement, pods.current) : null
  const ready =
    !stale &&
    observed?.ready &&
    placement.status === 'Applied' &&
    placement.observedGeneration === placement.desiredGeneration
  return (
    <article
      data-testid={`health-target-${placement.deploymentId}`}
      className="panel health-target"
      aria-label="Pod readiness"
    >
      <div className="panel__header">
        <h3 className="panel__title">Pod readiness</h3>
        <div className="row-actions">
          <StatusBadge
            data-testid="readiness-status"
            tone={
              words
                ? words.tone
                : ready
                  ? 'success'
                  : !observed || stale
                    ? 'neutral'
                    : observed.rolloutCurrent
                      ? 'warning'
                      : 'info'
            }
          >
            {words
              ? words.label
              : stale && result
                ? 'Stale observation'
                : ready
                  ? 'Ready'
                  : observed
                    ? observed.rolloutCurrent
                      ? 'Not ready'
                      : 'Rollout in progress'
                    : pods.status === 'loading'
                      ? 'Checking…'
                      : 'Readiness unavailable'}
          </StatusBadge>
          {!live && (
            <Button disabled={pods.status === 'loading'} onClick={() => void pods.refresh()}>
              Refresh readiness
            </Button>
          )}
        </div>
      </div>
      <p className="field__hint">
        Reconciliation: {deploymentStatus(placement).label} · desired generation{' '}
        {placement.desiredGeneration} · apply confirmed {placement.observedGeneration}.
        {result && <> Last observed {new Date(result.checkedAtUtc).toLocaleString()}.</>}
      </p>
      <ObservedPodDetails pods={pods} retry={live} />
    </article>
  )
}

/** The numbers, the pods and the warnings of one observation, and why there is none. */
export function ObservedPodDetails({
  pods,
  retry,
}: {
  pods: ObservedPods
  /** Offers to read again after a failure, where nothing else on the page does. */
  retry: boolean
}) {
  const [podsExpanded, setPodsExpanded] = useState(false)
  const { observed } = pods
  // Some operators report how many pods run, but not which. Their restarts are unknown then, not zero.
  const unnamed =
    observed?.pods.length === 0 && !observed.events.length && observed.currentReplicas > 0
  return (
    <>
      {pods.error && (
        <Notice tone="error">
          {pods.error} Previous evidence is stale; readiness is unknown.{' '}
          {retry && <Button onClick={() => void pods.refresh()}>Try again</Button>}
        </Notice>
      )}
      {pods.unavailableReason && <Notice>{observationProblem(pods.unavailableReason)}</Notice>}
      {observed && (
        <>
          <dl className="web-service-facts">
            <div>
              <dt>Desired / current</dt>
              <dd>
                {observed.desiredReplicas} / {observed.currentReplicas}
              </dd>
            </div>
            <div>
              <dt>Updated</dt>
              <dd>{observed.updatedReplicas}</dd>
            </div>
            <div>
              <dt>Ready / available</dt>
              <dd>
                {observed.readyReplicas} / {observed.availableReplicas}
              </dd>
            </div>
            {!unnamed && (
              <div>
                <dt>Restarts</dt>
                <dd>{observed.pods.reduce((total, pod) => total + pod.restartCount, 0)}</dd>
              </div>
            )}
          </dl>
          {observed.podsTruncated && (
            <Notice>
              Pod results are limited. Complete rollout readiness has not been established.
            </Notice>
          )}
          {!unnamed && (
            <details
              open={podsExpanded}
              onToggle={(event) => setPodsExpanded(event.currentTarget.open)}
            >
              <summary
                onClick={(event) => {
                  event.preventDefault()
                  setPodsExpanded((expanded) => !expanded)
                }}
              >
                Pods and warnings · {observed.pods.length} observed
              </summary>
              <DataTable
                items={observed.pods}
                itemKey={(pod) => pod.name}
                label="Observed pods"
                columns={[
                  { id: 'name', label: 'Pod', render: (pod) => <code>{pod.name}</code> },
                  {
                    id: 'state',
                    label: 'State',
                    render: (pod) =>
                      `${pod.phase} · ${pod.ready ? 'ready' : 'not ready'}${pod.currentGeneration ? '' : ' · earlier generation'}`,
                  },
                  { id: 'restarts', label: 'Restarts', render: (pod) => pod.restartCount },
                  {
                    id: 'reason',
                    label: 'Reason',
                    render: (pod) => pod.reasons.map(workloadReason).join(', ') || '—',
                  },
                ]}
              />
              {observed.events.map((event, index) => (
                <p key={`${event.reason}:${index}`} className="field__hint">
                  {workloadReason(event.reason)} · {event.count} occurrence
                  {event.count === 1 ? '' : 's'}
                  {event.lastSeenAtUtc && ` · ${new Date(event.lastSeenAtUtc).toLocaleString()}`}
                </p>
              ))}
              {observed.eventsUnavailableReason && (
                <Notice>
                  Warnings are unavailable ({observed.eventsUnavailableReason}). Pod observations
                  are shown separately.
                </Notice>
              )}
            </details>
          )}
        </>
      )}
    </>
  )
}
