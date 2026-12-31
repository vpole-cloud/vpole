// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { CopyFact } from '../../ui/CopyButton'
import { RelativeTime } from '../../ui/RelativeTime'
import { RunningInstances } from '../../ui/RunningInstances'
import type { ObservedPods } from '../operations/useObservedPods'
import {
  changeTitle,
  earlierReleases,
  failureReason,
  instanceProblems,
  isLive,
  wasApplied,
  isPending,
  ownInstances,
  shortSha,
  unansweredProbe,
  type RolloutNow,
} from './changeModel'
import { fetchWebServiceChange, fetchWebServiceChanges } from './changesApi'
import type { WebServiceChange } from './changeTypes'
import { imageAddress } from './imageModel'
import { instanceReason } from './instanceReasons'
import type { WebService } from './types'
import { useRelease } from './useRelease'
import { ServiceSource } from './ServiceSource'
import { rolloutNow, useSameRelease } from './useSameRelease'

/** The instances and the release that they run. What is newer than that stands on lines of its own. */
export function RunningNow({
  service,
  pods,
  onRefresh,
}: {
  service: WebService
  pods: ObservedPods | null
  onRefresh: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const { id, placement, spec } = service
  const shared = {
    scope: [api.baseUrl, api.tenantId],
    resourceGroupId: service.resourceGroupId,
    realtime: (['web-services', 'operations', 'source-builds'] as const).map((topic) => ({
      topic,
      tenantId: api.tenantId,
      resourceId: id,
    })),
    interval: 20000,
  }
  const current = useScopedQuery({
    ...shared,
    key: ['web-services', 'change', id, 'current'],
    // Before the first image there is no release to read.
    enabled: spec.image !== null,
    load: (signal) =>
      fetchWebServiceChange(api.baseUrl, id, 'current', credential(), api.tenantId, signal),
  })
  // The first page of Deployments: a build that is newer than every release stands at its top.
  const changes = useScopedQuery({
    ...shared,
    key: ['web-services', 'changes', id, null],
    load: (signal) =>
      fetchWebServiceChanges(api.baseUrl, id, undefined, credential(), api.tenantId, signal),
  })
  const newest = current.resource?.change
  const known = changes.resource?.items ?? []
  const [top] = known
  useVisibleRefresh(Boolean(newest && isPending(newest)), current.refresh, 2500, shared.realtime)
  useVisibleRefresh(Boolean(top && isPending(top)), changes.refresh, 2500, shared.realtime)
  useSameRelease(service, newest?.release?.revision, current.refresh, onRefresh)
  const now = rolloutNow(service, pods)
  // Before the first image nothing can run, whatever an observation finds.
  const started = pods !== null && spec.image !== null
  const observed = pods?.current
  const earlier = earlierReleases(newest ? ownInstances(newest, now) : null)
  const live = Boolean(newest && isLive(newest, now))
  return (
    <section className="panel" aria-label="Running now">
      <h2 className="panel__title">Running now</h2>
      {started ? (
        <RunningInstances pods={pods} explain={instanceReason} logs />
      ) : (
        <p>This service does not run yet.</p>
      )}
      {top && !top.release && <NewerBuild service={service} change={top} first={!newest} />}
      {newest && <NewestRelease service={service} change={newest} now={now} />}
      {earlier.unknown && (
        <p className="change__reason">
          An instance from before the newest release still runs. Its release is not known.
        </p>
      )}
      {current.failure && current.errorStatus !== 404 && (
        <Notice tone="error">
          {current.failure} It is not known which release runs.{' '}
          <Button onClick={() => void current.refresh()}>Try again</Button>
        </Notice>
      )}
      {/* The list has most earlier releases, so one is not read on its own before the list came. */}
      {(changes.resource || changes.failure) &&
        earlier.ids.map((releaseId) => (
          <EarlierRelease key={releaseId} service={service} releaseId={releaseId} known={known} />
        ))}
      {newest && (live || !earlier.ids.length) && (
        <ReleaseFacts
          service={service}
          change={newest}
          label={live ? 'Release' : 'Newest release'}
        />
      )}
      <dl className="web-service-facts">
        <ServiceSource service={service} />
        {started && (
          <div>
            <dt>Restarts</dt>
            <dd>
              {observed
                ? observed.pods.reduce((total, pod) => total + pod.restartCount, 0)
                : 'Unknown'}
            </dd>
          </div>
        )}
        <div>
          <dt>Outgoing internet access</dt>
          <dd>{spec.internetAccess ? 'Allowed' : 'Blocked'}</dd>
        </div>
        {placement && (
          <div>
            <dt>Compute</dt>
            <dd>{placement.compute.displayName}</dd>
          </div>
        )}
      </dl>
      {observed?.events.map((event, index) => (
        <p key={`${event.reason}:${index}`} className="field__hint">
          Warning: {instanceReason(event.reason)}, {event.count}{' '}
          {event.count === 1 ? 'time' : 'times'}
          {event.lastSeenAtUtc && (
            <>
              , last <RelativeTime at={event.lastSeenAtUtc} />
            </>
          )}
        </p>
      ))}
    </section>
  )
}

function useChangeHref(service: WebService) {
  const { navigation } = useAppServices()
  return (change: WebServiceChange) =>
    navigation.href('web-services', service.id, 'deployments', change.id)
}

/** A build above every release: it still runs, or it stopped before it made one. */
function NewerBuild({
  service,
  change,
  first,
}: {
  service: WebService
  change: WebServiceChange
  /** There is no release yet, so the build is newer than nothing. */
  first: boolean
}) {
  const href = useChangeHref(service)
  const what = first ? 'The last build' : 'A newer build'
  const state =
    change.stoppedAt === 'Build' ? 'failed' : change.stoppedAt ? 'made no release' : 'is running'
  return (
    <p className="change__reason" data-testid="newer-build">
      {what} {state}: <a href={href(change)}>{changeTitle(change)}</a>,{' '}
      <RelativeTime at={change.occurredAtUtc} />
    </p>
  )
}

/** Says why the newest release does not run on every instance. Says nothing when it does. */
function NewestRelease({
  service,
  change,
  now,
}: {
  service: WebService
  change: WebServiceChange
  now: RolloutNow
}) {
  const href = useChangeHref(service)
  const { failure, release } = change
  const own = ownInstances(change, now)
  if (!release) return null
  const problems = own?.ready ? [] : instanceProblems(own)
  const starting = release.outcome === 'Pending' || (own !== null && !own.ready)
  if (!failure && !starting) return null
  const name = <a href={href(change)}>Release {release.revision}</a>
  return (
    <p className="change__reason" data-testid="newest-release">
      {failure && service.placement?.status === 'Failed' ? (
        // The notice above the sections says why.
        <>
          {name}{' '}
          {!isLive(change, now)
            ? 'did not start.'
            : wasApplied(service.placement)
              ? 'runs, but its last check failed.'
              : 'runs, but its deployment failed.'}
        </>
      ) : failure ? (
        <>
          {name} {isLive(change, now) ? 'runs, but its deployment failed' : 'did not start'}:{' '}
          {failureReason(change) ?? (
            <>
              it stopped with the code <code>{failure.code}</code>.
            </>
          )}
        </>
      ) : problems.length ? (
        <>
          {name} does not start: {problems.join(' ')}
        </>
      ) : (
        <>
          {name} is starting. {unansweredProbe(own, service.spec.probes.readiness)}
        </>
      )}
    </p>
  )
}

function EarlierRelease({
  service,
  releaseId,
  known,
}: {
  service: WebService
  releaseId: string
  known: readonly WebServiceChange[]
}) {
  const { change, failure } = useRelease(service.id, releaseId, known)
  if (change) return <ReleaseFacts service={service} change={change} label="Release" />
  return failure ? (
    <p className="change__reason">An earlier release runs, but it could not be read.</p>
  ) : null
}

function ReleaseFacts({
  service,
  change,
  label,
}: {
  service: WebService
  change: WebServiceChange
  label: string
}) {
  const href = useChangeHref(service)
  const { build, commit, release } = change
  if (!release) return null
  return (
    <dl className="web-service-facts" data-testid={`release-${release.revision}`}>
      <div>
        <dt>{label}</dt>
        <dd>
          <a href={href(change)}>{release.revision}</a>
        </dd>
      </div>
      {commit && (
        <div>
          <dt>Commit</dt>
          <dd>
            <code>{shortSha(commit.sha)}</code>
            {build && ` on ${build.branch}`}
          </dd>
        </div>
      )}
      {release.image && <CopyFact wide name="Image" value={imageAddress(release.image)} />}
    </dl>
  )
}
