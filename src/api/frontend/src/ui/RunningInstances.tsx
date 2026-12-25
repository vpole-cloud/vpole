// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { podErrors } from '../modules/operations/deploymentStatus'
import type { ObservedPods } from '../modules/operations/useObservedPods'
import { Button, Notice } from './components'
import { AttentionIcon, CheckIcon, UpdatingIcon } from './icons'
import { observationProblem, workloadReason } from './workloadReasons'

/** The observed pods as numbered instances. Pod names and numbers belong to the deployment details. */
export function RunningInstances({ pods }: { pods: ObservedPods }) {
  const observed = pods.current
  if (!observed)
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
  const names = [...observed.pods].sort((one, other) =>
    one.name.localeCompare(other.name, 'en', { numeric: true }),
  )
  const count = Math.max(observed.desiredReplicas, names.length)
  return (
    <>
      <ul className="instance-tiles">
        {Array.from({ length: count }, (_, index) => {
          const pod = names.at(index)
          const [error] = pod ? podErrors(pod) : []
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
              {error && <span>{workloadReason(error)}</span>}
            </li>
          )
        })}
      </ul>
      {observed.podsTruncated && (
        <p className="field__hint">There are more instances than vPole can show.</p>
      )}
    </>
  )
}
