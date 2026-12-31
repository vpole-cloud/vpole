// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { FakePoleApi } from './fakePoleApi'
import { observation, resourceGroup, serviceWorkspace, webService } from './resources'
import { buildConfiguration, buildJob, buildLog, sourceRepository } from './sourceBuilds'
import { page } from './world'

const applications = resourceGroup('group-apps', { name: 'Applications', resourceCount: 1 })
const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

const user = (name: string) => ({
  kind: 'User',
  userId: `user-${name}`,
  email: `${name}@example.com`,
})
export const buildId = 'b'.repeat(24)

const release = (revision: number, minutes: number, changes: Record<string, unknown> = {}) => ({
  id: `release-${revision}`,
  revision,
  outcome: 'Succeeded',
  isCurrent: false,
  requestedAtUtc: minutesAgo(minutes),
  completedAtUtc: minutesAgo(minutes),
  image: {
    server: 'registry.example.com',
    name: 'alpha/checkout',
    tag: '4f1c9ab',
    digest: `sha256:${'d'.repeat(64)}`,
  },
  changes: null,
  rollback: 'Available',
  ...changes,
})
const image = (tag: string) => ({
  server: 'registry.example.com',
  name: 'alpha/checkout',
  tag,
  digest: `sha256:${'d'.repeat(64)}`,
})
const build = (id: string, minutes: number, changes: Record<string, unknown> = {}) => ({
  id,
  sourceRepositoryId: 'source-1',
  branch: 'main',
  progress: 'Built',
  phase: null,
  createdAtUtc: minutesAgo(minutes),
  startedAtUtc: minutesAgo(minutes),
  finishedAtUtc: new Date(Date.parse(minutesAgo(minutes)) + 80_000).toISOString(),
  ...changes,
})
const change = (id: string, minutes: number, changes: Record<string, unknown> = {}) => ({
  id,
  action: 'SourceBuild',
  occurredAtUtc: minutesAgo(minutes),
  actor: user('vera') as Record<string, unknown> | null,
  commit: null as { sha: string; title: string | null } | null,
  stoppedAt: null as string | null,
  failure: null as { code: string; message: string | null } | null,
  build: null as ReturnType<typeof build> | null,
  release: null as ReturnType<typeof release> | null,
  ...changes,
})
type Change = ReturnType<typeof change>

const commit = (title: string, sha: string) => ({ sha: sha.padEnd(40, '0'), title })
const instances = (revision: number, minutes: number, changes: Record<string, unknown> = {}) =>
  change(`release-${revision}`, minutes, {
    action: 'Update',
    actor: user('ada'),
    release: release(revision, minutes, {
      changes: [{ field: 'replicas', values: { before: '1', after: '2' } }],
      ...changes,
    }),
  })
const delivered = (current = true) =>
  change('c'.repeat(24), 12, {
    commit: commit('Show delivery dates', '4f1c9ab'),
    build: build('c'.repeat(24), 14),
    release: release(14, 12, {
      isCurrent: current,
      rollback: current ? 'CurrentRelease' : 'BuiltFromSource',
    }),
  })
const pod = (name: string, changes: Record<string, unknown> = {}) => ({
  name,
  phase: 'Running',
  ready: true,
  currentGeneration: true,
  restartCount: 0,
  reasons: [] as string[],
  releaseId: 'release-14' as string | null,
  ...changes,
})

interface Scene {
  changes: Change[]
  pods?: ReturnType<typeof pod>[]
  buildsIncluded?: boolean
  /** vPole builds the service from Git source. */
  source?: boolean
  service?: Record<string, unknown>
  placement?: Record<string, unknown>
}

const older = () => instances(12, 1440, { image: image('a83be02'), rollback: 'BuiltFromSource' })

/** The states of a deployment that its list and its page have to explain. */
export const deploymentScenes = {
  succeeded: (): Scene => ({ changes: [delivered(), older()] }),
  building: (): Scene => ({
    changes: [
      change(buildId, 1, {
        actor: user('ada'),
        commit: commit('Speed up the cart query', '9be21d0'),
        build: build(buildId, 1, { progress: 'Running', phase: 'Building', finishedAtUtc: null }),
      }),
      delivered(),
      older(),
    ],
  }),
  failedBuild: (): Scene => ({
    changes: [
      change(buildId, 3, {
        actor: user('ada'),
        commit: commit('Speed up the cart query', '9be21d0'),
        stoppedAt: 'Build',
        failure: {
          code: 'BuildKitBuildRejected',
          message: 'BuildKit could not pull a required base image.',
        },
        build: build(buildId, 3, { progress: 'Failed', phase: 'Building' }),
      }),
      delivered(),
      older(),
    ],
  }),
  failedRollout: (): Scene => ({
    changes: [
      change('e'.repeat(24), 5, {
        commit: commit('Try the new payment form', 'b07d2e1'),
        stoppedAt: 'Rollout',
        failure: {
          code: 'RegistryCredentialMismatch',
          message: 'Deployment failed (RegistryCredentialMismatch).',
        },
        build: build('e'.repeat(24), 7),
        release: release(15, 5, {
          image: image('b07d2e1'),
          outcome: 'Failed',
          isCurrent: true,
          rollback: 'CurrentRelease',
        }),
      }),
      delivered(false),
      older(),
    ],
    pods: [
      pod('checkout-old-1', { currentGeneration: false }),
      pod('checkout-old-2', { currentGeneration: false }),
    ],
    placement: {
      status: 'Failed',
      failureCode: 'RegistryCredentialMismatch',
      desiredGeneration: 2,
      observedGeneration: 1,
      failedAttempts: 1,
    },
  }),
  /** An attempt started the instances, and the last one still failed for good. */
  failedButRuns: (): Scene => ({
    changes: [
      change('e'.repeat(24), 5, {
        commit: commit('Try the new payment form', 'b07d2e1'),
        stoppedAt: 'Rollout',
        failure: {
          code: 'EgressPolicyReconciliationFailed',
          message: 'Deployment failed (EgressPolicyReconciliationFailed).',
        },
        build: build('e'.repeat(24), 7),
        release: release(15, 5, {
          image: image('b07d2e1'),
          outcome: 'Failed',
          isCurrent: true,
          rollback: 'CurrentRelease',
        }),
      }),
      delivered(false),
      older(),
    ],
    placement: {
      status: 'Failed',
      failureCode: 'EgressPolicyReconciliationFailed',
      desiredGeneration: 2,
      observedGeneration: 1,
      failedAttempts: 2,
    },
  }),
  /** The release runs, but vPole's later check of it failed for good. */
  failedCheck: (): Scene => ({
    changes: [delivered(), older()],
    placement: {
      status: 'Failed',
      failureCode: 'EgressPolicyReconciliationFailed',
      desiredGeneration: 2,
      observedGeneration: 2,
      failedAttempts: 1,
    },
  }),
  rollingOut: (): Scene => ({
    changes: [
      change('e'.repeat(24), 1, {
        commit: commit('Try the new payment form', 'b07d2e1'),
        build: build('e'.repeat(24), 3),
        release: release(15, 1, {
          image: image('b07d2e1'),
          isCurrent: true,
          rollback: 'CurrentRelease',
        }),
      }),
      delivered(false),
      older(),
    ],
    pods: [
      pod('checkout-old-1', { currentGeneration: false }),
      pod('checkout-new-1', {
        ready: false,
        reasons: ['ContainersNotReady'],
        releaseId: 'release-15',
      }),
    ],
  }),
  managedByGit: (): Scene => {
    const run = {
      kind: 'Automation',
      sourceType: 'pole/gitops-source',
      sourceId: 'gitops-source-1',
      runId: 'run-7',
    }
    return {
      changes: [
        { ...instances(14, 12, { isCurrent: true, rollback: 'CurrentRelease' }), actor: run },
        { ...instances(13, 90, { rollback: 'ManagedByGit' }), action: 'Create', actor: run },
      ],
      service: {
        gitOps: {
          sourceId: 'gitops-source-1',
          sourceUrl: 'https://github.com/example-organisation/configuration',
          blocker: null,
          pendingRemoval: false,
          configurationApplied: true,
        },
      },
    }
  },
  withoutBuilds: (): Scene => ({
    changes: [
      { ...delivered(), build: null, commit: { sha: '4f1c9ab'.padEnd(40, '0'), title: null } },
      older(),
    ],
    buildsIncluded: false,
    source: true,
  }),
  /** A service from an image, which can return to an earlier release. */
  fromImage: (): Scene => ({
    changes: [
      instances(14, 12, { image: image('3.8.1'), isCurrent: true, rollback: 'CurrentRelease' }),
      change('release-13', 90, {
        action: 'Update',
        actor: user('vera'),
        release: release(13, 90, {
          image: image('3.8.1'),
          changes: [
            {
              field: 'image',
              values: { before: 'alpha/checkout:3.8.0', after: 'alpha/checkout:3.8.1' },
            },
          ],
        }),
      }),
    ],
  }),
  publicAddress: (): Scene => ({
    changes: [delivered(), older()],
    service: { exposure: { mode: 'Public', generatedHostnameLabelPrefix: 'checkout' } },
    placement: {
      ingress: {
        ingressClassName: 'nginx',
        clusterIssuerName: 'letsencrypt',
        publicBaseDomain: 'example.com',
        hostnames: ['checkout.example.com'],
      },
    },
  }),
  empty: (): Scene => ({
    changes: [],
    pods: [],
    source: true,
    service: { lifecycle: 'AwaitingFirstArtifact' },
    placement: { status: 'Prepared', observedGeneration: 0 },
  }),
}
export type DeploymentScene = keyof typeof deploymentScenes

/** One web service in a scene. Returns its address and the changes, newest first. */
export const deploymentsOf = (api: FakePoleApi, name: DeploymentScene) => {
  const scene = deploymentScenes[name]()
  const plain = webService('svc-checkout', applications)
  const source = scene.source ?? scene.changes.some((item) => item.build)
  const first = scene.changes.length === 0
  const running = scene.changes.find((item) => item.release?.isCurrent)?.release?.image ?? null
  const service = webService('svc-checkout', applications, {
    name: 'checkout',
    placement: { ...plain.placement, ...scene.placement },
    spec: {
      ...plain.spec,
      image: running && { server: running.server, name: running.name, tag: running.tag },
      imageAuthority: source
        ? {
            mode: first ? 'PendingSourceBuild' : 'DeliveredSourceBuild',
            configurationId: 'build-config-1',
            jobId: first ? null : 'c'.repeat(24),
            generation: first ? null : 1,
            digest: first ? null : `sha256:${'d'.repeat(64)}`,
          }
        : null,
    },
    activeRevision: scene.changes.find((item) => item.release?.isCurrent)?.release?.revision ?? 1,
    ...scene.service,
  })
  serviceWorkspace(api, applications, [service])
  const path = `/api/v1/web-services/${service.id}/changes`
  const buildsIncluded = scene.buildsIncluded ?? true
  api.json('GET', path, { items: scene.changes, nextCursor: null, buildsIncluded })
  const end = (type: string, id: string, name: string) => ({
    resourceType: type,
    resourceId: id,
    name,
    resourceGroupId: applications.id,
  })
  const connections = [
    { id: 'connection-1', status: 'Applied', to: end('pole/postgresql', 'pg-1', 'checkout-db') },
    { id: 'connection-2', status: 'Pending', to: end('pole/redis', 'rd-1', 'sessions-cache') },
  ]
  api.on('GET', `/api/v1/resource-groups/${applications.id}/connections`, (request) => ({
    body: page(
      request,
      connections.map(({ id, status, to }) => ({
        id,
        name: id,
        source: end('pole/web-service', service.id, service.name),
        destination: to,
        status,
        failureCode: null,
        suspension: null,
      })),
    ),
  }))
  const current = scene.changes.find((item) => item.release?.isCurrent)
  if (!current) api.on('GET', `${path}/current`, () => ({ status: 404, body: { status: 404 } }))
  for (const item of scene.changes)
    for (const id of item === current ? [item.id, 'current'] : [item.id])
      api.json('GET', `${path}/${id}`, {
        change: item,
        buildsIncluded,
        externalSource: null,
        externalBuildUrl: null,
        variableCount: item.release ? 3 : null,
        portCount: item.release ? 1 : null,
        deploymentId: item.release && service.placement.deploymentId,
        deploymentGeneration: item.release && service.placement.desiredGeneration,
        traceId: item.release && '4bf92f3577b34da6a3ce929d0e0e4736',
        correlationId: null,
      })
  const pods = scene.pods ?? [pod('checkout-1'), pod('checkout-2')]
  api.on(
    'GET',
    `/api/v1/resource-deployments/${service.placement.deploymentId}/observation`,
    () => ({
      body: {
        ...observation(service.placement, {
          ready: pods.length > 0 && pods.every((item) => item.ready && item.currentGeneration),
          desiredReplicas: 2,
          pods,
        }),
        checkedAtUtc: new Date().toISOString(),
      },
    }),
  )
  const repository = sourceRepository()
  const configuration = buildConfiguration(service, repository, {
    recipe: { dockerfile: 'FROM node:24-alpine' },
  })
  if (source) {
    api.json('GET', '/api/v1/source-repositories', [repository])
    api.json('GET', '/api/v1/source-build-configurations', [configuration])
  }
  const jobs: ReturnType<typeof buildJob>[] = []
  for (const item of scene.changes)
    if (item.build) {
      const failed = item.build.progress === 'Failed'
      const job = {
        ...buildJob(item.build.id, configuration, repository, {
          status: failed ? 'failed' : item.build.progress === 'Running' ? 'building' : 'succeeded',
        }),
        commitSha: item.commit?.sha ?? '',
      }
      jobs.push(job)
      api.json('GET', `/api/v1/source-build-jobs/${job.id}`, job)
      api.json('GET', `/api/v1/source-build-jobs/${job.id}/logs`, {
        ...buildLog(job, [
          'Step 1/4 : FROM node:24-alpine\n',
          'Step 2/4 : COPY . .\n',
          failed ? 'ERROR: failed to pull node:24-alpine\n' : 'Step 3/4 : RUN npm ci\n',
        ]),
        captureState: item.build.progress === 'Running' ? 'Open' : 'Completed',
      })
    }
  api.on('GET', '/api/v1/source-build-jobs', (request) => ({ body: page(request, jobs) }))
  return {
    service,
    address: `/web-services/${service.id}/deployments`,
    overview: `/web-services/${service.id}/overview`,
    logs: `/web-services/${service.id}/logs`,
    changes: scene.changes,
  }
}
