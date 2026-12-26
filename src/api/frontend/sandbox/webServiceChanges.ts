// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  ChangeRelease,
  WebServiceChange,
  WebServiceChangeDetails,
} from '../src/modules/web-services/changeTypes'
import type { SandboxResources } from './resources'

type Service = SandboxResources['services'][number]
type Job = SandboxResources['jobs'][number]

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
const ada = { kind: 'User', userId: 'user-ada', email: 'ada@example.com' } as const
const vera = { kind: 'User', userId: 'user-vera', email: 'vera@example.com' } as const

const titles = ['Show delivery dates', 'Speed up the cart query', 'Add a page for returns']
const progressOf: Record<string, NonNullable<WebServiceChange['build']>['progress']> = {
  building: 'Running',
  failed: 'Failed',
}

/** The builds and releases of a service, newest first, as its Deployments page reads them. */
export function changesOf(
  service: Service,
  jobs: readonly Job[],
  /** The outcome of the newest release in the chosen state of deployments. */
  newest: Record<string, unknown>,
): WebServiceChangeDetails[] {
  const builds = jobs.filter((job) => job.webServiceId === service.id)
  const { activeRevision, gitOps, placement, spec } = service
  const releaseOf = (
    revision: number,
    at: string,
    changes: Partial<ChangeRelease> = {},
  ): ChangeRelease => {
    const isCurrent = revision === activeRevision
    return {
      id: `${service.id}-release-${revision}`,
      revision,
      outcome: 'Succeeded',
      isCurrent,
      requestedAtUtc: at,
      completedAtUtc: at,
      image: { ...spec.image!, digest: null },
      changes: null,
      rollback: isCurrent
        ? 'CurrentRelease'
        : gitOps
          ? 'ManagedByGit'
          : builds.length
            ? 'BuiltFromSource'
            : 'Available',
      ...changes,
      ...(isCurrent && {
        outcome: (newest.outcome as ChangeRelease['outcome'] | undefined) ?? 'Succeeded',
        completedAtUtc: newest.completedAtUtc === null ? null : at,
      }),
    }
  }
  const failed = (release: ChangeRelease | null) =>
    release?.outcome === 'Failed'
      ? {
          stoppedAt: 'Rollout' as const,
          failure: {
            code: placement.failureCode ?? 'ManifestInvalid',
            message: `Deployment failed (${placement.failureCode ?? 'ManifestInvalid'}).`,
          },
        }
      : { stoppedAt: null, failure: null }
  const details = (change: WebServiceChange): WebServiceChangeDetails => ({
    change,
    buildsIncluded: true,
    externalSource: null,
    externalBuildUrl: null,
    variableCount: change.release && Object.keys(spec.config.environmentVariables).length,
    portCount: change.release && spec.config.portMappings.length,
    deploymentId: change.release && placement.deploymentId,
    deploymentGeneration: change.release && placement.desiredGeneration,
    traceId: change.release && '4bf92f3577b34da6a3ce929d0e0e4736',
    correlationId: null,
  })

  const delivered = builds.filter((job) => job.state.releaseId)
  const fromBuilds = builds.map((job, index): WebServiceChange => {
    const minutes = 20 + index * 95
    const progress = progressOf[job.state.status] ?? 'Built'
    const order = delivered.indexOf(job)
    const release =
      order < 0
        ? null
        : releaseOf(activeRevision - order, minutesAgo(minutes - 2), {
            image: {
              ...spec.image!,
              tag: job.commitSha.slice(0, 7),
              digest: job.state.imageDigest as string | null,
            },
          })
    return {
      id: job.id,
      action: 'SourceBuild',
      occurredAtUtc: release?.requestedAtUtc ?? minutesAgo(minutes),
      actor: vera,
      commit: { sha: job.commitSha, title: titles[index % titles.length] },
      ...failed(release),
      ...(progress === 'Failed' && {
        stoppedAt: 'Build',
        failure: {
          code: job.state.failureCode ?? 'UnexpectedBuildFailure',
          message: job.state.failureMessage,
        },
      }),
      build: {
        id: job.id,
        sourceRepositoryId: job.sourceRepositoryId,
        branch: job.branch,
        progress,
        phase: job.state.phase,
        createdAtUtc: minutesAgo(minutes),
        startedAtUtc: minutesAgo(minutes),
        finishedAtUtc: progress === 'Running' ? null : minutesAgo(minutes - 1.4),
      },
      release,
    }
  })
  // The releases before the first build, or all of them when vPole does not build the service.
  const earlier = Array.from(
    { length: activeRevision - delivered.length },
    (_, index): WebServiceChange => {
      const revision = activeRevision - delivered.length - index
      const release = releaseOf(revision, minutesAgo(5000 + index * 1500), {
        ...(revision > 1 && {
          changes: [{ field: 'replicas', values: { before: '1', after: '2' } }],
        }),
      })
      return {
        id: release.id,
        action: revision > 1 ? 'Update' : 'Create',
        occurredAtUtc: release.requestedAtUtc,
        actor: gitOps
          ? {
              kind: 'Automation',
              sourceType: 'pole/gitops-source',
              sourceId: gitOps.sourceId,
              runId: 'run-6',
            }
          : ada,
        commit: null,
        ...failed(release),
        build: null,
        release,
      }
    },
  )
  return [...fromBuilds, ...earlier].map(details)
}
