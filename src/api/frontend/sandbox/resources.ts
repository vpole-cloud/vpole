// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { defaultProbeTimes } from '../src/modules/web-services/configurationDraft'
import type { TenantRole } from '../src/types'
import {
  backupArchive,
  backupDestination,
  backupOperation,
  backupPolicy,
} from '../ui-tests/support/backups'
import {
  functionApp,
  functionRelease,
  httpHandler,
  shopHandlers,
  shopRuns,
  shopUsage,
  startedRun,
  timerHandler,
  type Release,
} from '../ui-tests/support/functions'
import { gitOpsSource } from '../ui-tests/support/gitops'
import { invitation, member } from '../ui-tests/support/members'
import {
  domainZone,
  placement,
  postgresCluster,
  redisService,
  resourceGroup,
  webService,
} from '../ui-tests/support/resources'
import { seaweedFSBucket, seaweedFSInstance } from '../ui-tests/support/seaweedfs'
import { tenantSecret } from '../ui-tests/support/secrets'
import { telemetryExamples } from './telemetry'
import { buildConfiguration, buildJob, sourceRepository } from '../ui-tests/support/sourceBuilds'
import { gitOpsExamples } from './gitOps'
import type { SandboxState } from './state'

type Deployments = SandboxState['deployments']

const brokenWorkload = {
  ready: false,
  readyReplicas: 0,
  availableReplicas: 0,
  pods: [pod('Running', false, ['CrashLoopBackOff'], 12)],
  events: [{ reason: 'BackOff', count: 12, lastSeenAtUtc: '2026-11-01T09:00:00Z' }],
}

/** A failed attempt that Pole repeats by itself; its next attempt is always a few minutes ahead. */
const retrying = (failedAttempts: number, failureCode: string) => {
  const retryNotBeforeUtc = new Date(Date.now() + 4 * 60_000).toISOString()
  return {
    placement: {
      status: 'Failed',
      failureCode,
      desiredGeneration: 2,
      observedGeneration: 1,
      failedAttempts,
      retryable: true,
      retryNotBeforeUtc,
    },
    operation: {
      phase: 'Failed',
      attemptCount: failedAttempts,
      retryable: true,
      retryNotBeforeUtc,
    },
    workload: brokenWorkload,
    release: { outcome: 'Pending', completedAtUtc: null },
    restarted: true,
  }
}

interface DeploymentExample {
  placement: Record<string, unknown>
  operation: Record<string, unknown>
  workload: Workload
  release: Record<string, unknown>
  restarted: boolean
}

/** How a placement, its operation and its workload look in each deployment state. */
const deploymentStates = {
  healthy: () => ({
    placement: {},
    operation: {},
    workload: { pods: [pod('Running', true)] },
    release: {},
    restarted: false,
  }),
  /** Each resource has its own state; see `stateOf`. */
  mixed: (): DeploymentExample => ({
    placement: {},
    operation: {},
    workload: { pods: [pod('Running', true)] },
    release: {},
    restarted: false,
  }),
  /** Nothing was deployed yet, so there is nothing to observe. */
  creating: () => ({
    placement: { status: 'Reconciling', observedGeneration: 0 },
    operation: { phase: 'Running' },
    workload: { kind: 'Unavailable', reason: 'NotFound' },
    release: { outcome: 'Pending', completedAtUtc: null },
    restarted: false,
  }),
  /** Deployed, and the pods still start. */
  starting: () => ({
    placement: {},
    operation: {},
    workload: {
      ready: false,
      rolloutCurrent: false,
      readyReplicas: 0,
      availableReplicas: 0,
      pods: [pod('Pending', false, ['ContainerCreating'])],
    },
    release: {},
    restarted: false,
  }),
  /** Deployed, and a pod reports an error. */
  'not-ready': () => ({
    placement: {},
    operation: {},
    workload: brokenWorkload,
    release: {},
    restarted: true,
  }),
  progressing: () => ({
    placement: { status: 'Reconciling', desiredGeneration: 2, observedGeneration: 1 },
    operation: { phase: 'Running' },
    workload: {
      ready: false,
      rolloutCurrent: false,
      desiredReplicas: 2,
      updatedReplicas: 1,
      pods: [
        pod('Running', true),
        pod('Pending', false, ['WaitingForNetworkPolicy', 'PodInitializing']),
      ],
    },
    release: { outcome: 'Pending', completedAtUtc: null },
    restarted: false,
  }),
  retrying: () => retrying(2, 'TargetUnavailable'),
  'retrying-long': () => retrying(7, 'KubernetesApplyFailed'),
  failed: () => ({
    placement: {
      status: 'Failed',
      failureCode: 'ManifestInvalid',
      desiredGeneration: 2,
      observedGeneration: 1,
      failedAttempts: 1,
    },
    operation: { phase: 'Failed', attemptCount: 1 },
    workload: brokenWorkload,
    release: { outcome: 'Failed', failureMessage: 'The cluster rejected the new configuration.' },
    restarted: true,
  }),
} satisfies Record<Deployments, () => DeploymentExample>

function pod(phase: string, ready: boolean, reasons: string[] = [], restartCount = 0) {
  return {
    name: `workload-7d9f8c6b5-${ready ? 'x2k4p' : 'q8m1z'}`,
    phase,
    ready,
    currentGeneration: true,
    restartCount,
    reasons,
  }
}

type Workload = Record<string, unknown> & { pods?: ReturnType<typeof pod>[] }

/** The workload of a resource with several instances: the last one is in the state that the others left. */
export const workloadOf = (workload: Workload, resource: object): Workload => {
  const { mode, existingPostgresId } =
    (resource as { spec?: { mode?: string; existingPostgresId?: string | null } }).spec ?? {}
  // The operator of SeaweedFS reports how many pods run, but not which.
  if (mode) {
    const pods = mode === 'SingleNode' ? 4 : existingPostgresId ? 12 : 15
    const ready = workload.pods?.every((item) => item.ready) ? pods : pods - 1
    return {
      ...workload,
      desiredReplicas: pods,
      currentReplicas: pods,
      updatedReplicas: pods,
      readyReplicas: ready,
      availableReplicas: ready,
      pods: [],
      events: [],
    }
  }
  // The pods of a deleted resource are gone, and only its volumes stay.
  if ((resource as { lifecycle?: string }).lifecycle === 'Deleting')
    return {
      ...workload,
      desiredReplicas: 0,
      currentReplicas: 0,
      updatedReplicas: 0,
      readyReplicas: 0,
      availableReplicas: 0,
      pods: [],
      events: [],
    }
  const instances = (resource as { spec?: { instances?: number } }).spec?.instances ?? 1
  const { pods } = workload
  if (!pods || instances < 2) return workload
  const all = Array.from({ length: instances }, (_, index) => ({
    ...(index < instances - 1 ? pods[0] : pods.at(-1)!),
    name: `instance-${index + 1}`,
  }))
  const ready = all.filter((item) => item.ready).length
  return {
    ...workload,
    desiredReplicas: instances,
    currentReplicas: instances,
    updatedReplicas: instances,
    readyReplicas: ready,
    availableReplicas: ready,
    pods: all,
  }
}

export const deploymentState = (deployments: Deployments): DeploymentExample =>
  deploymentStates[deployments]()

/** The state of one resource, which differs between resources only in the mixed example. */
export const stateOf = (deployments: Deployments, id: string): DeploymentExample => {
  if (deployments === 'starting' && id === 'svc-mqtt-broker')
    // It runs already, but nothing answers its check yet.
    return {
      ...deploymentState('starting'),
      workload: { ...brokenWorkload, events: [], pods: [pod('Running', false)] },
    }
  if (deployments !== 'mixed') return deploymentState(deployments)
  if (['sw-media', 'svc-worker-31', 'rd-cache-05'].includes(id))
    return deploymentState('progressing')
  if (id === 'svc-worker-44') return deploymentState('failed')
  if (id !== 'svc-payments' && id !== 'svc-worker-17') return deploymentState('healthy')
  return {
    ...deploymentState('not-ready'),
    workload: { ...brokenWorkload, pods: [pod('Pending', false, ['ImagePullBackOff'])] },
  }
}

/** `count` items after the named ones, so a long inventory still starts with the familiar resources. */
const more = <T>(count: number, create: (number: string) => T) =>
  Array.from({ length: count }, (_, index) => create(String(index + 1).padStart(2, '0')))

/**
 * The resources of tenant Alpha. `many` adds enough of each to page through. Empty content uses the
 * typical resources too: lists then hide them, but a resource "created" by a form still opens.
 */
export const sandboxResources = (state: Pick<SandboxState, 'content' | 'deployments'>) => {
  const many = state.content === 'many'
  const count = (items: number) => (many ? items : 0)
  const at = (id: string, group: { defaultIsolationScopeId: string }) =>
    placement(id, group, stateOf(state.deployments, id).placement)

  const reachable = (
    id: string,
    group: { defaultIsolationScopeId: string },
    endpoint: { kind: string; host: string; port: number; scheme: string },
  ) => {
    const placement = at(id, group)
    return { ...placement, endpoints: placement.observedGeneration ? [endpoint] : [] }
  }
  const database = (id: string, group: { defaultIsolationScopeId: string }) =>
    reachable(id, group, {
      kind: 'PostgreSql',
      host: `${id}-rw.customer-data.svc.cluster.local`,
      port: 5432,
      scheme: 'postgresql',
    })
  const cache = (id: string, name: string, group: { defaultIsolationScopeId: string }) =>
    reachable(id, group, {
      kind: 'Redis',
      host: `redis-${name}-svc.applications.svc.cluster.local`,
      port: 6379,
      scheme: 'redis',
    })
  const storage = (id: string, group: { defaultIsolationScopeId: string }) =>
    reachable(id, group, {
      kind: 's3',
      host: `${id}-s3.customer-data.svc.cluster.local`,
      port: 8333,
      scheme: 'http',
    })

  const applications = resourceGroup('group-apps', {
    name: 'Applications',
    description: 'Customer-facing services',
    tags: ['production'],
  })
  const data = resourceGroup('group-data', {
    name: 'Customer data',
    description: 'Databases, caches and objects',
  })
  const loyalty = resourceGroup('group-loyalty', {
    name: 'Loyalty programme',
    description: 'Starts in spring',
  })
  // Some caches of a long inventory belong to the services that use them.
  const cacheGroup = (number: string) => (Number(number) <= 12 ? applications : data)
  const groups = [
    applications,
    data,
    loyalty,
    ...more(count(28), (number) =>
      resourceGroup(`group-team-${number}`, { name: `Team ${number}` }),
    ),
  ]

  const service = (id: string, changes: Parameters<typeof webService>[2] = {}) => {
    const placement = at(id, applications)
    // A service that nothing observed yet has only its first release.
    const activeRevision = placement.observedGeneration ? 3 : 1
    return { ...webService(id, applications, { activeRevision, ...changes }), placement }
  }
  const repository = sourceRepository()
  const checkoutSpec = webService('svc-checkout', applications).spec
  const checkout = service('svc-checkout', {
    name: 'checkout',
    tags: ['production', 'public'],
    // A release for each successful build after the one that created the service.
    activeRevision: count(40) + 2,
    spec: {
      ...checkoutSpec,
      config: {
        ...checkoutSpec.config,
        connectionEnvironmentReferences: {
          ORDERS_HOST: {
            connectionId: 'connection-orders',
            connection: 'orders-database',
            valueKind: 'Host' as const,
            configurationKey: null,
          },
        },
        secretEnvironmentReferences: {
          ORDERS_PASSWORD: {
            secretId: 'secret-db',
            secret: 'payments-database',
            key: 'DATABASE_PASSWORD',
          },
        },
      },
      imageAuthority: {
        mode: 'DeliveredSourceBuild',
        configurationId: 'build-config-1',
        jobId: 'build-ok',
        generation: 1,
        digest: `sha256:${'d'.repeat(64)}`,
      },
    },
  })
  const { source } = gitOpsExamples(checkout)[0]
  const payments = service('svc-payments', {
    name: 'payments-gateway',
    gitOps: {
      sourceId: source.id,
      sourceUrl: source.repository.displayUrl,
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  const services = [
    checkout,
    payments,
    service('svc-storefront', { name: 'storefront' }),
    // A worker: no ports, and only one check. Its metrics have a port of their own.
    service('svc-mail-worker', {
      name: 'mail-worker',
      spec: {
        ...checkoutSpec,
        config: { ...checkoutSpec.config, portMappings: [] },
        probes: {
          startup: null,
          liveness: { command: ['/app/worker', 'check', '--queue=mail'], ...defaultProbeTimes },
          readiness: null,
        },
        metrics: { port: 9090, path: '/metrics' },
        args: ['work', '--queue=mail'],
        userId: 1000,
      },
    }),
    // A server without an HTTP page.
    service('svc-mqtt-broker', {
      name: 'mqtt-broker',
      spec: {
        ...checkoutSpec,
        config: {
          ...checkoutSpec.config,
          portMappings: [
            { name: 'mqtt', servicePort: 1883, targetPort: '1883', protocol: 'TCP' },
            { name: 'dashboard', servicePort: 8083, targetPort: '8083', protocol: 'TCP' },
          ],
        },
        probes: {
          startup: { tcp: { port: '1883' }, ...defaultProbeTimes },
          liveness: { tcp: { port: '1883' }, ...defaultProbeTimes },
          readiness: { tcp: { port: '1883' }, ...defaultProbeTimes },
        },
      },
    }),
    ...more(count(60), (number) => service(`svc-worker-${number}`, { name: `worker-${number}` })),
  ]

  const postgres = [
    postgresCluster('pg-orders', data, {
      name: 'orders-primary',
      placement: database('pg-orders', data),
      spec: {
        instances: 3,
        storage: 100,
        storageProfileId: 'standard',
        version: 17,
        replicationMode: 'SynchronousHa',
      },
    }),
    postgresCluster('pg-analytics', data, {
      name: 'analytics',
      placement: database('pg-analytics', data),
    }),
    // One database for each state of backups; see `backups` below.
    ...(['billing', 'inventory', 'staging'] as const).map((name) =>
      postgresCluster(`pg-${name}`, data, { name, placement: database(`pg-${name}`, data) }),
    ),
    postgresCluster('pg-checkout', applications, {
      name: 'checkout-db',
      placement: database('pg-checkout', applications),
    }),
    ...more(count(40), (number) =>
      postgresCluster(`pg-tenant-${number}`, data, {
        name: `tenant-db-${number}`,
        placement: database(`pg-tenant-${number}`, data),
      }),
    ),
    postgresCluster('pg-retired', data, {
      name: 'retired-db',
      revision: 3,
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
      deletionDeadlineUtc: '2099-01-01T00:00:00Z',
      placement: database('pg-retired', data),
    }),
  ]
  const redis = [
    redisService('rd-sessions', applications, {
      name: 'sessions-cache',
      tags: ['sessions', 'checkout'],
      placement: cache('rd-sessions', 'sessions-cache', applications),
    }),
    ...more(count(40), (number) =>
      redisService(`rd-cache-${number}`, cacheGroup(number), {
        name: `cache-${number}`,
        placement: cache(`rd-cache-${number}`, `cache-${number}`, cacheGroup(number)),
      }),
    ),
    redisService('rd-retired', data, {
      name: 'retired-cache',
      revision: 3,
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
      deletionDeadlineUtc: '2099-01-01T00:00:00Z',
      placement: cache('rd-retired', 'retired-cache', data),
    }),
  ]
  const seaweedFS = [
    seaweedFSInstance('sw-media', applications, {
      name: 'media-store',
      tags: ['media'],
      placement: storage('sw-media', applications),
    }),
    seaweedFSInstance('sw-documents', data, {
      name: 'documents',
      tags: ['contracts'],
      spec: {
        mode: 'Replicated',
        storage: { sizeGb: 100, storageProfileId: 'standard' },
        existingPostgresId: 'pg-orders',
      },
      placement: storage('sw-documents', data),
    }),
    seaweedFSInstance('sw-retired', data, {
      name: 'retired-store',
      revision: 3,
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
      deletionDeadlineUtc: '2099-01-01T00:00:00Z',
      placement: storage('sw-retired', data),
    }),
    ...more(count(30), (number) =>
      seaweedFSInstance(`sw-archive-${number}`, data, {
        name: `archive-${number}`,
        placement: storage(`sw-archive-${number}`, data),
      }),
    ),
  ]
  const connectionOf = (
    source: { id: string; name: string; resourceGroupId: string },
    destinationType: string,
    destination: { id: string; name: string; resourceGroupId: string },
    status = state.deployments === 'creating' ? 'Pending' : 'Applied',
  ) => {
    const end = (resourceType: string, { id, name, resourceGroupId }: typeof source) => ({
      resourceType,
      resourceId: id,
      name,
      resourceGroupId,
    })
    return {
      id: `connection-${source.id}-${destination.id}`,
      name: `${source.name}-${destination.name}`,
      source: end('pole/web-service', source),
      destination: end(destinationType, destination),
      status,
      failureCode: status === 'Failed' ? 'NamespaceUnavailable' : null,
      suspension: null,
    }
  }
  const storefront = services[2]
  const checkoutDatabase = postgres.find((item) => item.id === 'pg-checkout')!
  const functionOf = (
    id: string,
    releases: Release[],
    {
      usage = [],
      runs = [],
      ...changes
    }: Parameters<typeof functionApp>[3] & {
      usage?: ReturnType<typeof shopUsage>
      runs?: ReturnType<typeof shopRuns>
    } = {},
  ) => {
    const app = functionApp(id, applications, releases, changes)
    return {
      id,
      name: app.name,
      resourceGroupId: applications.id,
      placement: at(id, applications),
      app,
      releases,
      usage,
      runs,
    }
  }
  const agoUtc = (hours: number) => new Date(Date.now() - hours * 3600000).toISOString()
  const readyAtUtc = agoUtc(48)
  const shopJobs = functionRelease(
    'fn-shop-jobs',
    4,
    Object.values(shopHandlers),
    { type: 'active', readyAtUtc },
    {
      createdAtUtc: readyAtUtc,
      configuration: {
        // The host is a copy from the connection with the database.
        environmentVariables: {
          LOG_LEVEL: 'info',
          DB_HOST: `${checkoutDatabase.name}.${checkoutDatabase.resourceGroupId}.svc`,
          DB_PORT: '5432',
        },
        secretReferences: {
          ORDERS_PASSWORD: {
            secretId: 'secret-db',
            secret: 'payments-database',
            key: 'DATABASE_PASSWORD',
          },
        },
      },
    },
  )
  const { create, status, stock, report } = shopHandlers
  const replaced = { type: 'retired', readyAtUtc: agoUtc(200) } as const
  const earlierShopJobs = [
    functionRelease('fn-shop-jobs', 3, [create, status, stock, report], replaced, {
      createdAtUtc: agoUtc(200),
    }),
    functionRelease(
      'fn-shop-jobs',
      2,
      [create, stock, timerHandler('nightly-report', '0 1 * * *')],
      {
        type: 'failed',
        failure: {
          code: 'activation',
          message:
            'Function revision did not become ready before the activation deadline (30 seconds).',
          reason: 'CrashLoopBackOff',
        },
      },
      { createdAtUtc: agoUtc(220) },
    ),
    functionRelease('fn-shop-jobs', 1, [create, stock], replaced, { createdAtUtc: agoUtc(300) }),
  ]
  const functions = [
    functionOf('fn-shop-jobs', [shopJobs, ...earlierShopJobs], {
      name: 'shop-jobs',
      usage: shopUsage(shopJobs),
      runs: [
        startedRun('run-by-hand', shopJobs, report, 90, 'Succeeded', {
          userId: 'user-ada',
          email: 'ada@example.com',
        }),
        ...shopRuns(shopJobs, earlierShopJobs[0]),
      ],
    }),
    // The update failed, and the release before it stays live.
    functionOf(
      'fn-webhooks',
      [
        functionRelease(
          'fn-webhooks',
          5,
          [httpHandler('payment-event')],
          {
            type: 'failed',
            failure: {
              code: 'agent-metadata',
              message: 'The container does not define the handler "payment-event".',
              reason: null,
            },
          },
          { createdAtUtc: agoUtc(3) },
        ),
        functionRelease('fn-webhooks', 4, [
          httpHandler('payment'),
          httpHandler('cache-reset', { exposure: 'Internal' }),
        ]),
      ],
      { name: 'webhooks' },
    ),
    functionOf(
      'fn-invoice-mail',
      [
        functionRelease('fn-invoice-mail', 3, [timerHandler('send-invoices', '30 6 * * 1-5')], {
          type: 'provisioning',
          startFailures: null,
        }),
        functionRelease('fn-invoice-mail', 2, [timerHandler('send-invoices', '0 6 * * 1-5')]),
      ],
      { name: 'invoice-mail', gitOps: payments.gitOps },
    ),
    functionOf(
      'fn-image-resize',
      [
        functionRelease(
          'fn-image-resize',
          1,
          [httpHandler('resize')],
          {
            type: 'failed',
            failure: {
              code: 'activation',
              message:
                'Function revision did not become ready before the activation deadline (30 seconds).',
              reason: 'ImagePullBackOff',
            },
          },
          {
            configuration: {
              environmentVariables: {},
              // Somebody deleted this secret.
              secretReferences: {
                STORAGE_KEY: { secretId: 'secret-gone', secret: null, key: 'accessKey' },
              },
            },
          },
        ),
      ],
      { name: 'image-resize' },
    ),
    functionOf('fn-nightly-jobs', [], { name: 'nightly-jobs' }),
    ...more(count(30), (number) =>
      functionOf(
        `fn-task-${number}`,
        [functionRelease(`fn-task-${number}`, 1, [timerHandler('run', '*/15 * * * *')])],
        { name: `task-${number}` },
      ),
    ),
  ]
  const connections = [
    {
      ...connectionOf(checkout, 'pole/postgresql', checkoutDatabase),
      id: 'connection-shop-jobs',
      name: 'shop-jobs-orders',
      source: {
        resourceType: 'pole/function-app',
        resourceId: functions[0].id,
        name: functions[0].name,
        resourceGroupId: functions[0].resourceGroupId,
      },
    },
    connectionOf(checkout, 'pole/postgresql', checkoutDatabase),
    connectionOf(checkout, 'pole/redis', redis[0]),
    connectionOf(checkout, 'pole/postgresql', postgres[0]),
    connectionOf(
      payments,
      'pole/postgresql',
      checkoutDatabase,
      state.deployments === 'mixed' ? 'Failed' : undefined,
    ),
    connectionOf(storefront, 'pole/web-service', checkout),
    connectionOf(storefront, 'pole/seaweedfs', seaweedFS[0]),
    ...more(count(60), (number) =>
      connectionOf(
        services[Number(number) + 2],
        'pole/redis',
        redis[1 + ((Number(number) * 7) % (Number(number) % 3 ? 4 : 12))],
      ),
    ),
  ]
  const buckets = [
    seaweedFSBucket(seaweedFS[0], 'thumbnails'),
    seaweedFSBucket(seaweedFS[0], 'old-uploads', {
      revision: 2,
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
      deletionDeadlineUtc: '2099-01-01T00:00:00Z',
    }),
    seaweedFSBucket(seaweedFS[1], 'signed-contracts'),
    seaweedFSBucket(seaweedFS[2], 'old-site'),
  ]
  const secrets = [
    tenantSecret('secret-db', applications, {
      name: 'payments-database',
      keyNames: ['DATABASE_PASSWORD', 'DATABASE_USER'],
      currentVersion: 3,
      revision: 3,
    }),
    tenantSecret('secret-s3', data, {
      name: 'backup-storage',
      keyNames: ['accessKeyId', 'secretAccessKey'],
    }),
    tenantSecret('secret-telemetry', applications, {
      name: 'telemetry-token',
      purpose: 'Token of the telemetry provider',
      keyNames: ['authorization'],
    }),
    tenantSecret('secret-stripe', applications, {
      name: 'stripe-keys',
      purpose: 'Payments of the shop',
      keyNames: ['STRIPE_SECRET_KEY', 'STRIPE_WEBHOOK_SECRET'],
      currentVersion: 0,
      missingValueKeys: ['STRIPE_SECRET_KEY', 'STRIPE_WEBHOOK_SECRET'],
      gitOps: {
        sourceId: source.id,
        sourceUrl: source.repository.displayUrl,
        blocker: null,
        pendingRemoval: false,
        configurationApplied: true,
      },
    }),
    tenantSecret('secret-orders', data, {
      name: 'orders-credentials',
      purpose: 'Administrator of the database',
      keyNames: ['password', 'username'],
      managedBy: {
        resourceType: 'pole/postgresql',
        resourceId: postgres[0].id,
        bindingId: 'binding-owner',
        purpose: 'credentials',
        sharingPolicy: 'Shareable',
      },
    }),
    tenantSecret('secret-checkout-db', applications, {
      name: 'checkout-db-app',
      purpose: 'Administrator of the database',
      keyNames: ['password', 'username'],
      managedBy: {
        resourceType: 'pole/postgresql',
        resourceId: 'pg-checkout',
        bindingId: 'binding-owner',
        purpose: 'credentials',
        sharingPolicy: 'Shareable',
      },
    }),
    ...more(count(60), (number) =>
      tenantSecret(`secret-api-${number}`, applications, { name: `api-key-${number}` }),
    ),
  ]
  const zone = {
    ...domainZone,
    label: 'shop',
    domain: 'shop.apps.test',
    technicalName: 'shop',
  }
  const zones = [
    zone,
    {
      ...zone,
      id: 'zone-campaign',
      label: 'campaign',
      domain: 'campaign.apps.test',
      technicalName: 'campaign',
    },
    {
      ...zone,
      id: 'zone-partners',
      label: 'partners',
      domain: 'partners.apps.test',
      technicalName: 'partners',
      gitOps: {
        sourceId: source.id,
        sourceUrl: source.repository.displayUrl,
        blocker: null,
        pendingRemoval: false,
        configurationApplied: true,
      },
    },
    {
      ...zone,
      id: 'zone-generated',
      label: 'pole-generated-alpha-6f1c9e',
      domain: 'pole-generated-alpha-6f1c9e.apps.test',
      kind: 'generated',
      technicalName: null,
    },
    ...more(count(30), (number) => ({
      ...zone,
      id: `zone-customer-${number}`,
      label: `Customer ${number}`,
      domain: `customer-${number}.apps.test`,
    })),
  ]

  const configuration = buildConfiguration(checkout, repository, {
    recipe: { dockerfile: 'FROM node:24-alpine\nCOPY . .\nCMD ["node", "server.js"]' },
  })
  const jobs = [
    ...(state.deployments === 'progressing'
      ? [
          buildJob('build-running', configuration, repository, {
            status: 'building',
            phase: 'Building',
            completedAtUtc: null,
            imageReference: null,
            imageDigest: null,
            releaseId: null,
          }),
        ]
      : []),
    buildJob('build-ok', configuration, repository),
    buildJob('build-failed', configuration, repository, {
      status: 'failed',
      imageReference: null,
      imageDigest: null,
      releaseId: null,
      failureCode: 'BuildKitBuildRejected',
      failureMessage: 'BuildKit could not read the build context.',
    }),
    ...more(count(40), (number) => buildJob(`build-${number}`, configuration, repository)),
  ]

  const gitOps = gitOpsExamples(checkout)
  const sources = [
    ...gitOps.map((item) => item.source),
    ...more(count(60), (number) => gitOpsSource(`source-${number}`)),
  ]

  // Copies are made at 03:00 UTC, so "Last good copy" is always from the last night.
  const night = (daysAgo: number, minute = 0) => {
    const day = new Date()
    if (day.getUTCHours() < 4) daysAgo++
    return new Date(
      Date.UTC(day.getUTCFullYear(), day.getUTCMonth(), day.getUTCDate() - daysAgo, 3, minute),
    ).toISOString()
  }
  const destination = backupDestination('dest-s3', {
    name: 'offsite-s3',
    bucket: 'acme-backups',
    prefix: 'alpha',
    resourceGroupId: data.id,
    isolationScopeId: data.defaultIsolationScopeId,
  })
  const destinations = [
    destination,
    backupDestination('dest-old', {
      ...destination,
      id: 'dest-old',
      name: 'old-bucket',
      endpoint: 'https://storage.example.net',
      bucket: 'legacy-backups',
      prefix: '',
    }),
    backupDestination('dest-git', {
      ...destination,
      id: 'dest-git',
      name: 'archive-eu',
      bucket: 'archive-eu',
      gitOps: {
        sourceId: source.id,
        sourceUrl: source.repository.displayUrl,
        blocker: null,
        pendingRemoval: false,
        configurationApplied: true,
      },
    }),
  ]
  const [, analytics, billing, inventory] = postgres
  const policyOf = (id: string, { id: resourceId }: { id: string }, changes = {}) =>
    backupPolicy(id, {
      name: id,
      resourceGroupId: data.id,
      resourceType: 'pole/postgresql',
      resourceId,
      destinationId: destination.id,
      archiveId: `archive-${resourceId}`,
      nextScheduledAt: night(-1),
      lastSuccessfulBackupAt: night(0, 10),
      walArchivingStatus: 'Healthy',
      ...changes,
    })
  const policies = [
    policyOf('nightly', postgres[0], { archiveId: 'archive-orders' }),
    policyOf('analytics-backups', analytics, { lastSuccessfulBackupAt: night(2, 10) }),
    policyOf('billing-backups', billing, {
      suspended: true,
      nextScheduledAt: null,
      lastSuccessfulBackupAt: night(9, 10),
    }),
    policyOf('inventory-backups', inventory, { lastSuccessfulBackupAt: null }),
  ]
  const archiveOf = (id: string, changes = {}) =>
    backupArchive(id, { resourceGroupId: data.id, resourceType: 'pole/postgresql', ...changes })
  const archives = [
    archiveOf('archive-orders', {
      resourceId: postgres[0].id,
      resourceName: postgres[0].name,
      serverName: 'orders-primary-2',
      storageGiB: 100,
      active: true,
    }),
    archiveOf('archive-orders-old', {
      resourceId: postgres[0].id,
      resourceName: postgres[0].name,
      destinationId: 'dest-old',
      storageGiB: 100,
    }),
    ...[analytics, billing, inventory].map((cluster) =>
      archiveOf(`archive-${cluster.id}`, {
        resourceId: cluster.id,
        resourceName: cluster.name,
        serverName: `${cluster.name}-1`,
        active: true,
      }),
    ),
    archiveOf('archive-retired', {
      resourceId: 'pg-legacy',
      resourceName: 'legacy-billing',
      serverName: 'legacy-billing-1',
      destinationId: 'dest-old',
    }),
  ]
  const nightlyCopies = (archiveId: string, first: number, last: number) =>
    Array.from({ length: last - first + 1 }, (_, index) => ({
      backupId: `${archiveId}-${night(first + index).slice(0, 10)}`,
      completedAt: night(first + index, 10),
    }))
  const copies: Record<string, { backupId: string; completedAt: string }[]> = {
    'archive-orders': nightlyCopies('orders', 0, 13),
    'archive-orders-old': nightlyCopies('orders-old', 14, 20),
    'archive-pg-analytics': nightlyCopies('analytics', 2, 13),
    'archive-pg-billing': nightlyCopies('billing', 9, 20),
    'archive-retired': nightlyCopies('legacy', 60, 66),
  }
  const operationOf = (id: string, archiveId: string, at: string, changes = {}) =>
    backupOperation(id, {
      resourceGroupId: data.id,
      archiveId,
      kind: 'ScheduledBackup',
      state: 'Succeeded',
      createdAt: at,
      updatedAt: at,
      ...changes,
    })
  const denied = { state: 'Failed', failureCode: 'backup-storage-access-denied' }
  const operations = [
    operationOf('backup-orders-0', 'archive-orders', night(0)),
    operationOf('backup-failed', 'archive-pg-analytics', night(0), denied),
    operationOf('restore-orders', 'archive-orders', night(1, 45), {
      kind: 'Restore',
      newResourceId: 'pg-staging',
      targetTime: night(1, 30),
    }),
    operationOf('backup-orders-1', 'archive-orders', night(1)),
    operationOf('backup-failed-1', 'archive-pg-analytics', night(1), denied),
    operationOf('backup-orders-2', 'archive-orders', night(2)),
    operationOf('backup-analytics-2', 'archive-pg-analytics', night(2), { kind: 'Backup' }),
    ...more(count(60), (number) =>
      operationOf(`backup-${number}`, 'archive-orders', night(2 + Number(number))),
    ),
  ]

  const roles: TenantRole[] = ['Admin', 'Member', 'Viewer']
  const members = [
    { ...member('m-ada', 'ada@example.com', 'Owner'), userId: 'user-ada' },
    member('m-grace', 'grace@example.com', 'Admin'),
    member('m-linus', 'linus@example.com', null, [
      { resourceGroupId: applications.id, role: 'Member' },
      { resourceGroupId: data.id, role: 'Viewer' },
    ]),
    { ...member('m-vera', 'vera@example.com', 'Viewer'), userId: 'user-vera' },
    ...more(count(40), (number) =>
      member(`m-${number}`, `person-${number}@example.com`, roles[Number(number) % roles.length]),
    ),
  ]
  const invitations = [
    invitation('invitation-1', 'new.colleague@example.com'),
    invitation('invitation-2', 'bounced@example.com', { deliveryStatus: 'Failed' }),
  ]

  return {
    groups,
    services,
    functions,
    postgres,
    redis,
    seaweedFS,
    buckets,
    connections,
    secrets,
    zones,
    repositories: [repository],
    configurations: [configuration],
    jobs,
    sources,
    gitOps,
    backups: {
      destinations,
      policies,
      archives,
      operations,
      copies,
    },
    telemetry: telemetryExamples({
      applications,
      data,
      services,
      postgres,
      redis,
      seaweedFS,
      source,
      many,
    }),
    members,
    invitations,
  }
}

export type SandboxResources = ReturnType<typeof sandboxResources>

/** Every resource with a deployment, with the resource type it is registered under. */
export const deployedResources = (resources: SandboxResources) => [
  ...resources.services.map((resource) => ({
    type: 'pole/web-service',
    resource,
    placements: [resource.placement],
  })),
  ...(
    [
      ['pole/function-app', resources.functions],
      ['pole/postgresql', resources.postgres],
      ['pole/redis', resources.redis],
      ['pole/seaweedfs', resources.seaweedFS],
    ] as const
  ).flatMap(([type, items]) =>
    items.map((resource) => ({
      type,
      resource,
      placements: resource.placement ? [resource.placement] : [],
    })),
  ),
]
