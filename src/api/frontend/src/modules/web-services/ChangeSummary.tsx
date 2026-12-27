// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { RelativeTime } from '../../ui/RelativeTime'
import {
  changeSteps,
  changeTitle,
  earlierReleases,
  failureReason,
  instanceProblems,
  isLive,
  ownInstances,
  unansweredProbe,
  type RolloutNow,
} from './changeModel'
import type { WebServiceChange } from './changeTypes'
import { ChangeSteps } from './ChangeSteps'
import type { WebService } from './types'
import { useRelease } from './useRelease'

/** One change: its heading, who made it and when, its steps, and why it stopped or still waits. */
export function ChangeSummary({
  service,
  change,
  buildsIncluded,
  now,
  known,
  actor,
  href,
  actions,
}: {
  service: WebService
  change: WebServiceChange
  buildsIncluded: boolean
  now: RolloutNow
  /** Changes that the page has already, to name an earlier release without another read. */
  known: readonly WebServiceChange[]
  actor: ReactNode
  /** The page of the change. Without it the heading belongs to the page itself. */
  href?: string
  actions?: ReactNode
}) {
  const { release } = change
  const title = changeTitle(change)
  return (
    <>
      <div className="change__header">
        <div>
          <div className="change__heading">
            <h2 className="panel__title">{href ? <a href={href}>{title}</a> : title}</h2>
            {isLive(change, now) && <span className="change__live">Live</span>}
          </div>
          <p className="change__facts">
            {release && <>Release {release.revision}, </>}
            {actor && <>{actor}, </>}
            <RelativeTime at={change.occurredAtUtc} />
          </p>
        </div>
        {actions}
      </div>
      <ChangeSteps steps={changeSteps(change, buildsIncluded, now)} />
      <Explanation service={service} change={change} now={now} known={known} />
    </>
  )
}

function Explanation({
  service,
  change,
  now,
  known,
}: {
  service: WebService
  change: WebServiceChange
  now: RolloutNow
  known: readonly WebServiceChange[]
}) {
  const { failure } = change
  // A release that Kubernetes refused can be the current one while an earlier one still serves.
  const current = ownInstances(change, now)
  const problems = current?.ready ? [] : instanceProblems(current)
  const waiting = current?.ready ? null : unansweredProbe(current, service.spec.probes.readiness)
  const earlier = earlierReleases(current)
  return (
    <>
      {failure && (
        <p className="change__reason">
          {failureReason(change) ?? (
            <>
              It stopped with the code <code>{failure.code}</code>.
            </>
          )}
        </p>
      )}
      {problems.map((problem) => (
        <p key={problem} className="change__reason">
          {problem}
        </p>
      ))}
      {waiting && <p className="change__reason">{waiting}</p>}
      {earlier.ids.length > 0 && (
        <p className="change__reason">
          {earlier.ids.map((id, index) => (
            <span key={id}>
              {index > 0 && ' '}
              <ReleaseName serviceId={service.id} releaseId={id} known={known} /> still serves
              requests.
            </span>
          ))}
        </p>
      )}
      {earlier.unknown && (
        <p className="change__reason">
          An instance from before this release still runs. Its release is not known.
        </p>
      )}
    </>
  )
}

function ReleaseName({
  serviceId,
  releaseId,
  known,
}: {
  serviceId: string
  releaseId: string
  known: readonly WebServiceChange[]
}) {
  const revision = useRelease(serviceId, releaseId, known).change?.release?.revision
  return revision ? <>Release {revision}</> : <>An earlier release</>
}
