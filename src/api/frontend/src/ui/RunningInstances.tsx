// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { podErrors, waitingForNetworkPolicy } from '../modules/operations/deploymentStatus'
import { inInstanceOrder } from '../modules/operations/instanceOrder'
import type { ObservedPods } from '../modules/operations/useObservedPods'
import { Button, Notice } from './components'
import { AttentionIcon, CheckIcon, UpdatingIcon } from './icons'
import {
  kubernetesReason,
  observationProblem,
  waitsForNetworkRules,
  workloadReason,
} from './workloadReasons'

/** The observed pods as numbered instances. Pod names and numbers belong to the deployment details. */
export function RunningInstances({
  pods,
  explain = workloadReason,
  logs = false,
}: {
  pods: ObservedPods
  explain?: (code: string) => string
  /** Whether the resource has a page with its logs. */
  logs?: boolean
}) {
  const observed = pods.current
  if (!observed) return <NotObserved pods={pods} />
  const names = inInstanceOrder(observed.pods)
  const count = Math.max(observed.desiredReplicas, names.length)
  const waits = names.some(
    (pod) => !pod.ready && !podErrors(pod).length && pod.reasons.includes(waitingForNetworkPolicy),
  )
  return (
    <>
      <ul className="instance-tiles">
        {Array.from({ length: count }, (_, index) => {
          const pod = names.at(index)
          const [error] = pod ? podErrors(pod) : []
          const meaning = error && kubernetesReason(error, { logs })
          const [state, Icon, word] = pod?.ready
            ? (['ready', CheckIcon, 'Ready'] as const)
            : error
              ? (['attention', AttentionIcon, 'Not ready'] as const)
              : (['updating', UpdatingIcon, pod ? 'Starting' : 'Not started'] as const)
          return (
            <li key={pod?.name ?? index} className={`instance-tile instance-tile--${state}`}>
              <strong>Instance {index + 1}</strong>
              <span className="instance-tile__state">
                <Icon />
                {word}
              </span>
              {meaning && <span>{meaning}</span>}
              {error && <span>{explain(error)}</span>}
            </li>
          )
        })}
      </ul>
      {waits && <p className="field__hint">{waitsForNetworkRules}</p>}
      {observed.podsTruncated && (
        <p className="field__hint">There are more instances than vPole can show.</p>
      )}
    </>
  )
}

/** How many pods are ready, for a resource whose operator reports the numbers but not the pods. */
export function RunningCount({ pods }: { pods: ObservedPods }) {
  const observed = pods.current
  if (!observed) return <NotObserved pods={pods} />
  const { readyReplicas, desiredReplicas } = observed
  return (
    <p>
      <strong>
        {readyReplicas} of {desiredReplicas}
      </strong>{' '}
      {desiredReplicas === 1 ? 'pod is' : 'pods are'} ready.
    </p>
  )
}

function NotObserved({ pods }: { pods: ObservedPods }) {
  return pods.error ? (
    <Notice tone="error">
      {pods.error} It is not known what runs now.{' '}
      <Button onClick={() => void pods.refresh()}>Try again</Button>
    </Notice>
  ) : (
    <p className="field__hint" role="status">
      {pods.unavailableReason
        ? `It is not known what runs now. ${observationProblem(pods.unavailableReason)}`
        : 'Checking the instances…'}
    </p>
  )
}
