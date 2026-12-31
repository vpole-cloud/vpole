// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fieldName, fromTo } from '../audit/fields'
import type { ResourcePlacement, WorkloadObservation } from '../operations/types'
import { deploymentStatus, podErrors } from '../operations/deploymentStatus'
import { kubernetesReason } from '../../ui/workloadReasons'
import { instanceReason } from './instanceReasons'
import type { ProbeConfig } from './types'
import type { ChangeStep, RollbackAvailability, WebServiceChange } from './changeTypes'

type Observed = Extract<WorkloadObservation, { kind: 'Observed' }>

/**
 * What is known now about the current release. Older releases have only what was recorded. The changes and
 * the service are separate reads, so one of them can already know a newer release than the other.
 */
export interface RolloutNow {
  /** The release that the placement and the observation belong to. */
  revision: number
  placement: ResourcePlacement | null
  /** Only a fresh observation of this very generation. */
  observed: Observed | null
}

export interface Step {
  name: ChangeStep
  /** `unknown` claims neither success nor failure. */
  state: 'done' | 'running' | 'failed' | 'none' | 'unknown'
  detail: string
}

export const shortSha = (sha: string) => sha.slice(0, 7)

const actions: Record<string, string> = {
  Create: 'Create the service',
  Update: 'Change the configuration',
  Redeploy: 'Deploy again',
  Rollback: 'Roll back',
  ImageTagUpdate: 'Change the image',
  SourceBuild: 'Build from source',
  HostnameChanged: 'Change the addresses',
}

/** The heading of a change: its commit, or what was asked for. */
export function changeTitle({ action, commit, release }: WebServiceChange) {
  if (commit) return commit.title ?? `Commit ${shortSha(commit.sha)}`
  const [first, ...others] = release?.changes ?? []
  if (action !== 'Update' || !first) return actions[action] ?? 'Change the service'
  const values = fromTo(first)
  const more = others.length ? `, and ${others.length} more` : ''
  return `Change ${fieldName(first.field)}${values ? ` ${values}` : ''}${more}`
}

/** "1 min 12 s". Null when a time is missing, or the clocks of two servers disagree. */
export function duration(from: string | null, to: string | null) {
  const seconds = from && to ? Math.round((Date.parse(to) - Date.parse(from)) / 1000) : -1
  if (!(seconds >= 0)) return null
  if (seconds < 60) return `${seconds} s`
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return seconds % 60 ? `${minutes} min ${seconds % 60} s` : `${minutes} min`
  return minutes % 60 ? `${Math.floor(minutes / 60)} h ${minutes % 60} min` : `${minutes / 60} h`
}

const phases: Record<string, string> = {
  Queued: 'waiting to start',
  Cloning: 'getting the code',
  Analyzing: 'reading the Dockerfile',
  Building: 'building the image',
  Pushing: 'storing the image',
  Deploying: 'finishing',
}

function buildStep({ action, build, commit }: WebServiceChange, buildsIncluded: boolean): Step {
  const step = (state: Step['state'], detail: string): Step => ({ name: 'Build', state, detail })
  if (!build) {
    if (action === 'SourceBuild' && !buildsIncluded) return step('unknown', 'not shown to you')
    return step('none', commit ? 'built outside vPole' : 'not needed')
  }
  switch (build.progress) {
    case 'Queued':
      return step('running', phases.Queued)
    case 'Running':
      return step('running', phases[build.phase ?? ''] ?? 'running')
    case 'Failed':
      return step('failed', 'failed')
    case 'Built':
      return step('done', duration(build.startedAtUtc, build.finishedAtUtc) ?? 'done')
  }
}

function releaseStep({ build, release, stoppedAt }: WebServiceChange): Step {
  const step = (state: Step['state'], detail: string): Step => ({ name: 'Release', state, detail })
  if (release)
    return step(
      'done',
      release.image ? `image ${release.image.tag}` : `release ${release.revision}`,
    )
  if (stoppedAt === 'Release') return step('failed', 'not made')
  if (stoppedAt === 'Build') return step('none', 'not reached')
  return build?.progress === 'Built' ? step('running', 'starting') : step('none', 'waiting')
}

function rolloutStep(change: WebServiceChange, now: RolloutNow): Step {
  const { release, stoppedAt } = change
  const step = (state: Step['state'], detail: string): Step => ({ name: 'Rollout', state, detail })
  if (!release) return step('none', stoppedAt ? 'not reached' : 'waiting')
  if (stoppedAt === 'Rollout' || release.outcome === 'Failed') return step('failed', 'failed')
  if (release.outcome === 'Superseded') return step('none', 'replaced by a newer release')
  if (!release.isCurrent)
    // Nobody recorded whether the instances of an older release became ready.
    return release.outcome === 'Succeeded'
      ? step('done', 'applied')
      : step('none', 'replaced by a newer release')
  const observed = ownInstances(change, now)
  if (
    release.revision === now.revision &&
    now.placement &&
    deploymentStatus(now.placement).kind === 'retrying'
  )
    return step('running', 'trying again')
  if (release.outcome === 'Pending') return step('running', 'starting')
  if (!observed) return step('unknown', 'applied, instances not known')
  const own = observed.pods.filter((pod) => pod.currentGeneration)
  const ready = own.filter((pod) => pod.ready).length
  // Kubernetes counts the instances; a cut list of them would count too few.
  const detail = observed.podsTruncated
    ? `${observed.desiredReplicas} instances wanted`
    : `${ready} of ${observed.desiredReplicas} instances ready`
  if (observed.ready) return step('done', detail)
  return step(own.some((pod) => podErrors(pod).length) ? 'failed' : 'running', detail)
}

export const changeSteps = (
  change: WebServiceChange,
  buildsIncluded: boolean,
  now: RolloutNow,
): Step[] => [buildStep(change, buildsIncluded), releaseStep(change), rolloutStep(change, now)]

/** The instances of this release, only when it is current in both reads. */
export const ownInstances = ({ release }: WebServiceChange, now: RolloutNow) =>
  release?.isCurrent && release.revision === now.revision ? now.observed : null

/**
 * Which earlier releases still run while the current one starts, by the IDs of their instances. For a
 * moment after an apply that keeps the pods they carry the earlier ID, so only instances of an earlier
 * generation count. `unknown` says that such an instance does not name its release.
 */
export function earlierReleases(observed: Observed | null) {
  const earlier = observed?.pods.filter((pod) => !pod.currentGeneration && pod.ready) ?? []
  const ids = [...new Set(earlier.flatMap(({ releaseId }) => (releaseId ? [releaseId] : [])))]
  return { ids, unknown: earlier.some(({ releaseId }) => !releaseId) }
}

/**
 * Whether ready instances run this release now. The generation decides for the current one: for a moment
 * after an apply that keeps the pods, they still carry the ID of the release before.
 */
export const isLive = ({ release }: WebServiceChange, { revision, observed }: RolloutNow) =>
  Boolean(
    release &&
    observed?.pods.some(
      (pod) =>
        pod.ready &&
        (pod.currentGeneration ? release.revision === revision : pod.releaseId === release.id),
    ),
  )

/** Whether vPole still works on this change, so the page has to read it often. */
export const isPending = ({ build, release }: WebServiceChange) =>
  release
    ? release.outcome === 'Pending'
    : build?.progress === 'Queued' || build?.progress === 'Running'

/** Why the instances of the current release are not ready, in the words of the other pages. */
export function instanceProblems(observed: Observed | null) {
  const codes = new Set(
    (observed?.pods ?? []).filter((pod) => pod.currentGeneration).flatMap(podErrors),
  )
  // The same container has one after the other, so two instances would say the same twice.
  if (codes.has('CrashLoopBackOff')) codes.delete('Error')
  return [...codes].map((code) => kubernetesReason(code, { logs: true }) ?? instanceReason(code))
}

/** What the readiness check of a running instance still waits for; null when that is not the reason. */
export function unansweredProbe(observed: Observed | null, probe: ProbeConfig | null | undefined) {
  const waiting = observed?.pods.some(
    (pod) =>
      pod.currentGeneration && !pod.ready && pod.phase === 'Running' && !podErrors(pod).length,
  )
  if (!waiting) return null
  if (probe?.http)
    return `The application has not answered on ${probe.http.path} at port ${probe.http.port} yet.`
  if (probe?.tcp)
    return `The application does not accept connections on port ${probe.tcp.port} yet.`
  return probe?.command ? 'The command of the readiness check has not succeeded yet.' : null
}

/**
 * The failures of a rollout that vPole does not try again, as the web service adapter names them. While it
 * tries again the release is pending, and the notice above the sections names that failure.
 */
const rolloutFailures: Record<string, string> = {
  ConnectionConfigurationUnavailable:
    'A variable names a connection that is suspended or not there any more. Look at Connections.',
  SecretConfigurationUnavailable:
    'A variable names a secret or a key that the service may not use any more. Look at Connections.',
  RegistryCredentialMismatch:
    'The saved registry credential does not belong to the registry of the image.',
  PublicIngressTargetPortUnavailable: 'The service has no port for its public address.',
  IngressConfigurationMissing: 'The service is public, but it has no public address.',
  IngressHostnamesMissing: 'The service is public, but it has no public address.',
  EgressPolicyReconciliationFailed:
    'Kubernetes already has a network rule with the name that this service needs, and vPole did not make it.',
  IngressPolicyReconciliationFailed:
    'Kubernetes already has a network rule with the name that this service needs, and vPole did not make it.',
}

type PlacementResult = Pick<
  ResourcePlacement,
  'failureCode' | 'observedGeneration' | 'desiredGeneration'
>

/** vPole also checks an applied release again from time to time, and that check can fail. */
export const wasApplied = ({ observedGeneration, desiredGeneration }: PlacementResult) =>
  observedGeneration >= desiredGeneration

/**
 * What the banner of a service says about a release that failed for good. An attempt can start the
 * instances and still fail, so the banner does not say that they do not run.
 */
export const failedRelease = (revision: number, placement: PlacementResult) =>
  `${wasApplied(placement) ? `Release ${revision} was applied, but the last check of it failed` : `The deployment of release ${revision} failed`}. ${rolloutFailures[placement.failureCode ?? ''] ?? `It stopped with the code ${placement.failureCode}.`}`

/** Why a change failed, in words; null when only a code says it. */
export const failureReason = ({ failure, stoppedAt }: WebServiceChange) =>
  // The message of a rollout only repeats its code.
  (stoppedAt === 'Rollout' ? rolloutFailures[failure?.code ?? ''] : failure?.message) ?? null

/** Why the reader cannot return to a release, where the page says it. */
export const rollbackRefusals: Partial<Record<RollbackAvailability, string>> = {
  ManagedByGit: 'This service changes in its Git repository. Revert the change there.',
  BuiltFromSource:
    'vPole builds this service from source, so it cannot return to an earlier image. Revert the commit and deploy again.',
  ReleaseNotSucceeded: 'This release was never applied, so there is nothing to return to.',
  NoPublicPort: 'This release has no port for the public address that the service has now.',
  ServiceNotActive: 'The service cannot change now.',
}

/** The address that a CI system reported, when a browser may open it as a web page. */
export function webAddress(value: string | null) {
  const url = value && URL.canParse(value) ? new URL(value) : null
  return url && ['https:', 'http:'].includes(url.protocol) ? url.href : null
}
