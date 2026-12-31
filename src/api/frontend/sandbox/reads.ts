// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PlatformAuditRecord } from '../src/modules/audit/types'
import type { WebService } from '../src/modules/web-services/types'
import { readyCluster } from '../src/test/platformCluster'
import { openCluster, pausedCluster } from '../src/test/cluster'
import type { FakePoleApi, RecordedRequest } from '../ui-tests/support/fakePoleApi'
import {
  availableComputeProfile,
  connectionEndpoints,
  largerComputeProfile,
  defaultIsolationScope,
  deploymentTarget,
  hostnameBinding,
  hostnameUsage,
  observation,
  operation,
  registration,
  runtimeCell,
  storageProfile,
} from '../ui-tests/support/resources'
import { functionDetails, runsOf } from '../ui-tests/support/functions'
import { member } from '../ui-tests/support/members'
import { runtimeDiagnostics, runtimeInstance, runtimeLogStream } from '../ui-tests/support/runtime'
import { seaweedFSStorageProfile } from '../ui-tests/support/seaweedfs'
import { secretProjection, secretUsage } from '../ui-tests/support/secrets'
import { buildLog, gitConnection, offeredRepository } from '../ui-tests/support/sourceBuilds'
import { alpha, beta, gitOpsPage, page } from '../ui-tests/support/world'
import { sandboxComputeProfiles, sandboxComputeProfileUsage } from './computeProfiles'
import { platformActivity, resourceActivity, tenantActivity } from './activity'
import {
  deployedResources,
  deploymentState,
  stateOf,
  workloadOf,
  type SandboxResources,
} from './resources'
import { sandboxCluster, sandboxStorageClasses } from './platformCluster'
import type { SandboxState } from './state'
import { changesOf } from './webServiceChanges'

const v1 = '/api/v1'

/** A query parameter; ASP.NET Core binds them case-insensitively. */
const parameter = (request: RecordedRequest, name: string) =>
  [...request.query].find(([key]) => key.toLowerCase() === name.toLowerCase())?.[1]

const slice = <T>(items: readonly T[], number: number, size: number) =>
  items.slice((number - 1) * size, number * size)

/** One page of `items`, filtered by the request's text and group where an item has a name or group. */
export const listing = <T extends object>(request: RecordedRequest, items: readonly T[]) => {
  const text = parameter(request, 'search')?.toLowerCase()
  const group = parameter(request, 'resourceGroupId')
  const matching = items.filter(
    (item) =>
      (!text || !('name' in item) || String(item.name).toLowerCase().includes(text)) &&
      (!group || !('resourceGroupId' in item) || item.resourceGroupId === group),
  )
  const frame = page<T>(request)
  return {
    ...frame,
    items: slice(matching, frame.pageNumber, frame.pageSize),
    totalCount: matching.length,
  }
}

const gitOpsListing = <T>(request: RecordedRequest, items: readonly T[]) => {
  const { page: number, pageSize } = gitOpsPage(request)
  return gitOpsPage(request, slice(items, number, pageSize), items.length > number * pageSize)
}

/** One page of a cursor listing; the cursor is the offset of the next item. */
const cursorListing = <T>(request: RecordedRequest, items: readonly T[]) => {
  const start = Number(parameter(request, 'after') ?? 0)
  const end = start + Number(parameter(request, 'pageSize') ?? 25)
  return { items: items.slice(start, end), nextCursor: items.length > end ? String(end) : null }
}

/** A page of a history with the filters of the API. */
const history = (request: RecordedRequest, records: readonly PlatformAuditRecord[]) => {
  const [type, actor, actorId, from, to] = [
    'subjectType',
    'actorType',
    'actorId',
    'from',
    'to',
  ].map((name) => parameter(request, name))
  return {
    ...cursorListing(
      request,
      records.filter(
        (item) =>
          (!type || item.subjects.some((subject) => subject.type === type)) &&
          (!actor || item.actor.kind === actor) &&
          (!actorId || Object.values(item.actor).includes(actorId)) &&
          (!from || item.occurredAtUtc >= from) &&
          (!to || item.occurredAtUtc < to),
      ),
    ),
    retentionDays: 365,
  }
}

const idAt = (request: RecordedRequest, index: number) =>
  decodeURIComponent(request.path.split('/')[index])

const notFound = {
  status: 404,
  headers: { 'Content-Type': 'application/problem+json' },
  body: { status: 404, title: 'Not Found', detail: 'The resource was not found.' },
}

/** Answers `GET <root>/<id><suffix>` for each item by its ID, and 404 for any other ID. */
const byId = <T extends { id: string }>(
  api: FakePoleApi,
  root: string,
  items: readonly T[],
  body: (item: T, request: RecordedRequest) => unknown = (item) => item,
  suffix = '',
) => {
  const index = root.split('/').length
  api.on('GET', new RegExp(`^${root}/[^/]+${suffix}$`), (request) => {
    const item = items.find((candidate) => candidate.id === idAt(request, index))
    return item ? { body: body(item, request) } : notFound
  })
}

const connected = (end: { resourceType: string; resourceId: string; name: string }) => ({
  resourceType: end.resourceType,
  resourceId: end.resourceId,
  name: end.name,
})

/**
 * What the deletion dialog of a kind asks to confirm. Only the first resource has connections, so both forms of the
 * dialog can be seen: the `checkout` service uses it or, when it is the service itself, it uses the `orders` database.
 */
const deletionConnections = (
  api: FakePoleApi,
  root: string,
  resourceType: string,
  items: readonly { id: string; name: string }[],
  checkout: { id: string; name: string },
  orders: { id: string; name: string },
) =>
  api.on('GET', new RegExp(`^${root}/[^/]+/deletion$`), (request) => {
    const item = items.find(({ name }) => `${root}/${name}/deletion` === request.path)
    if (!item) return notFound
    if (item !== items[0]) return { body: { confirmation: null, visible: [], hiddenCount: 0 } }
    const used =
      item.id === checkout.id
        ? { resourceType: 'pole/postgresql', resourceId: orders.id, name: orders.name }
        : { resourceType, resourceId: item.id, name: item.name }
    return {
      body: {
        confirmation: 'sandbox-connections',
        visible: [
          {
            id: `connection-${item.id}`,
            name: `${checkout.name}-data`,
            source: {
              resourceType: 'pole/web-service',
              resourceId: checkout.id,
              name: checkout.name,
            },
            destination: used,
          },
        ],
        hiddenCount: 2,
      },
    }
  })

/** What reached the cluster of a resource that uses a Secret. */
const deliveryOf = (deployments: SandboxState['deployments'], version: number) => {
  const before = version > 1 ? version - 1 : null
  switch (deployments) {
    case 'creating':
      return { health: 'Pending', appliedVersion: null }
    case 'progressing':
      return { health: 'Pending', appliedVersion: before }
    case 'retrying':
    case 'retrying-long':
      return { health: 'Failed', appliedVersion: before, failureCode: 'TransportUnavailable' }
    case 'failed':
      return { health: 'Failed', appliedVersion: before, failureCode: 'TargetDisabled' }
    default:
      return { health: 'Ready', appliedVersion: version }
  }
}

/** Beta has no resources, but the sandbox's owner is a Viewer there, so somebody else owns it. */
const betaMembers = [
  { ...member('m-beta-owner', 'katherine@example.com', 'Owner'), tenantId: beta.id },
  {
    ...member('m-beta-ada', 'ada@example.com', 'Viewer'),
    tenantId: beta.id,
    userId: 'user-ada',
    isDefault: false,
  },
]

/**
 * Everything a member of a tenant reads. Lists show `listed`; one resource is found in `known`, so
 * an empty tenant can still open what a form "created".
 */
export const tenantReads = (
  api: FakePoleApi,
  state: Pick<SandboxState, 'deployments' | 'requirements' | 'user'>,
  listed: SandboxResources,
  known: SandboxResources,
) => {
  const now = new Date().toISOString()
  const deployment = deploymentState(state.deployments)
  const running = deployedResources(known)
  const groupOf = (id: string) => known.groups.find((group) => group.id === id)

  // Resource groups
  const inventory = deployedResources(listed)
  const undeployed = (
    type: string,
    items: readonly { id: string; name: string; resourceGroupId: string }[],
  ) => items.map((resource) => ({ type, resource, placements: [] }))
  // The server orders the resources of a group by type.
  const registered = [
    ...inventory,
    ...undeployed('pole/secret', listed.secrets),
    ...undeployed('pole/backup-destination', listed.backups.destinations),
  ].sort((one, other) => one.type.localeCompare(other.type))
  const registrationsOf = (groupId: string) =>
    registered
      .filter((item) => item.resource.resourceGroupId === groupId)
      .map(({ type, resource, placements }) =>
        registration(
          type,
          resource,
          placements[0],
          'deletionDeadlineUtc' in resource
            ? (resource.deletionDeadlineUtc as string | null)
            : null,
        ),
      )
  const counted = listed.groups.map((group) => ({
    ...group,
    resourceCount: registrationsOf(group.id).length,
  }))
  api.on('GET', `${v1}/resource-groups`, (request) => ({ body: listing(request, counted) }))
  byId(
    api,
    `${v1}/resource-groups`,
    known.groups,
    (group) => counted.find(({ id }) => id === group.id) ?? group,
  )
  byId(
    api,
    `${v1}/resource-groups`,
    known.groups,
    (group) => [
      defaultIsolationScope(group),
      ...(group.id === known.groups[0].id
        ? [
            {
              ...defaultIsolationScope(group),
              id: `${group.id}-staging`,
              name: 'staging',
              isDefault: false,
            },
            {
              ...defaultIsolationScope(group),
              id: `${group.id}-partners`,
              name: 'partners',
              isDefault: false,
              gitOps: known.services[1].gitOps,
            },
          ]
        : []),
    ],
    '/isolation-scopes',
  )
  const cell = (groupId: string, scope: string, namespace: string, changes = {}) =>
    runtimeCell(
      { id: `${groupId}-${scope}`, resourceGroupId: groupId },
      { kubernetesNamespace: namespace, createdAtUtc: now, updatedAtUtc: now, ...changes },
    )
  byId(
    api,
    `${v1}/resource-groups`,
    known.groups,
    (group) =>
      group.id === known.groups[0].id
        ? [
            cell(group.id, 'default', 'pole-t-66f0a1b2-is-66f0a1b2c3d4e5f6a7b8c9d0'),
            cell(
              group.id,
              'staging',
              'pole-t-66f0a1b2-is-671c5e08b94d2f3a6e7081c5',
              state.deployments === 'mixed'
                ? {
                    state: 'failed',
                    failureCode: 'NetworkPolicyApplyFailed',
                    retryNotBeforeUtc: new Date(Date.now() + 4 * 60_000).toISOString(),
                  }
                : {},
            ),
          ]
        : registrationsOf(group.id).length
          ? [cell(group.id, 'default', 'pole-t-66f0a1b2-is-6702d9b1f5a84c3e7d60b2f9')]
          : [],
    '/runtime-cells',
  )
  byId(
    api,
    `${v1}/resource-groups`,
    known.groups,
    (group, request) =>
      listing(
        request,
        listed.connections.filter(({ source, destination }) =>
          [source.resourceGroupId, destination.resourceGroupId].includes(group.id),
        ),
      ),
    '/connections',
  )
  byId(
    api,
    `${v1}/resource-groups`,
    known.groups,
    (group, request) => {
      const search = (parameter(request, 'search') ?? '').toLowerCase()
      const type = parameter(request, 'resourceType')
      return listing(
        request,
        registrationsOf(group.id).filter(
          ({ displayName, resourceTypeId }) =>
            displayName.toLowerCase().includes(search) && (!type || type === resourceTypeId),
        ),
      )
    },
    '/resources',
  )

  // Deployments
  const operationsOf = (items: ReturnType<typeof deployedResources>) =>
    items.flatMap(({ type, resource, placements }) =>
      placements.map((placement) =>
        operation(
          type,
          resource,
          resource.resourceGroupId,
          placement,
          stateOf(state.deployments, resource.id).operation,
        ),
      ),
    )
  api.on('GET', `${v1}/resource-deployments/operations`, (request) => {
    const id = parameter(request, 'resourceId')
    const type = parameter(request, 'resourceType')
    const group = parameter(request, 'resourceGroupId')
    const shown = operationsOf(id ? running : inventory).filter(
      (item) =>
        (!id || item.deployment.resourceId === id) &&
        (!type || item.deployment.resourceType === type) &&
        (!group || item.deployment.resourceGroupId === group),
    )
    const retrying = state.deployments.startsWith('retrying')
    const count = (phase: string) => shown.filter((item) => item.phase === phase).length
    return {
      body: {
        ...listing(request, shown),
        counts: {
          waiting: 0,
          accepted: 0,
          running: count('Running'),
          applied: count('Applied'),
          retrying: retrying ? shown.length : 0,
          failed: retrying ? 0 : count('Failed'),
        },
        checkedAtUtc: now,
      },
    }
  })
  const placed = running.flatMap(({ type, resource, placements }) =>
    placements.map((placement) => ({ id: placement.deploymentId, type, resource, placement })),
  )
  const deployments = `${v1}/resource-deployments`
  api.on('GET', deployments, (request) => ({
    body: placed
      .filter((item) => item.resource.id === parameter(request, 'resourceId'))
      .map((item) => item.placement),
  }))
  // The console marks an observation stale after 45 seconds, so it is always taken just now.
  const observed = ({ placement, resource }: (typeof placed)[number]) => {
    const { workload } = stateOf(state.deployments, resource.id)
    return {
      ...observation(placement),
      ...('kind' in workload
        ? { observation: workload }
        : observation(placement, workloadOf(workload, resource))),
      checkedAtUtc: now,
    }
  }
  byId(api, deployments, placed, observed, '/observation')
  api.on('GET', `${deployments}/observations`, (request) => {
    const ids = request.query.getAll('deploymentId')
    return { body: placed.filter(({ id }) => ids.includes(id)).map(observed) }
  })
  byId(
    api,
    deployments,
    placed,
    ({ type, resource, placement }) => ({
      ...runtimeDiagnostics(type, resource.id, placement, {
        kind: 'Available',
        instances: [
          runtimeInstance(`${resource.name}-7d9f8c6b5-x2k4p`, [
            { name: 'main', kind: 'Application', previousAvailable: deployment.restarted },
          ]),
        ],
        instancesTruncated: false,
        events: [],
        eventsTruncated: false,
        eventsUnavailableReason: null,
      }),
      deploymentRevision: placement.deploymentRevision,
      desiredGeneration: placement.desiredGeneration,
      checkedAtUtc: now,
    }),
    '/diagnostics',
  )
  api.on('GET', new RegExp(`^${deployments}/[^/]+/runtime-logs$`), () => ({
    headers: { 'Content-Type': 'application/x-ndjson' },
    text: runtimeLogStream(
      ['Starting', 'Listening on port 80', 'GET / 200 3ms', 'GET /health 200 1ms']
        .map((line, second) => `2026-11-01T09:00:0${second}.000000000Z ${line}\n`)
        .join(''),
      'StreamEnded',
    ),
  }))

  // Functions
  const functions = `${v1}/function-apps`
  api.on('GET', functions, (request) => ({
    body: listing(
      request,
      listed.functions.map(({ app }) => app),
    ),
  }))
  byId(api, functions, known.functions, ({ app, releases }) => functionDetails(app, releases))
  byId(api, functions, known.functions, ({ releases }) => releases, '/revisions')
  api.on('GET', new RegExp(`^${functions}/[^/]+/deletion$`), ({ path }) => {
    const item = known.functions.find(({ name }) => `${functions}/${name}/deletion` === path)
    if (!item) return notFound
    const visible = known.connections.filter(({ source }) => source.resourceId === item.id)
    return {
      body: {
        confirmation: visible.length ? 'sandbox-connections' : null,
        visible: visible.map(({ id, name, source, destination }) => ({
          id,
          name,
          source: connected(source),
          destination: connected(destination),
        })),
        hiddenCount: 0,
      },
    }
  })
  byId(
    api,
    functions,
    known.functions,
    ({ runs }, { query }) => runsOf(runs, query.get('failedOnly')),
    '/invocations',
  )
  byId(
    api,
    functions,
    known.functions,
    ({ usage }) => ({ aggregatedThroughUtc: usage.length ? now : null, buckets: usage }),
    '/usage',
  )

  // Web services
  const services = `${v1}/web-services`
  api.on('GET', services, (request) => ({ body: listing(request, listed.services) }))
  byId(api, services, known.services)
  const changes = (service: (typeof known.services)[number]) =>
    changesOf(service, known.jobs, stateOf(state.deployments, service.id).release)
  byId(
    api,
    services,
    known.services,
    (service, request) => ({
      ...cursorListing(
        request,
        changes(service).map(({ change }) => change),
      ),
      buildsIncluded: true,
    }),
    '/changes',
  )
  api.on('GET', new RegExp(`^${services}/[^/]+/changes/[^/]+$`), (request) => {
    const service = known.services.find(({ id }) => id === idAt(request, 4))
    const wanted = idAt(request, 6)
    const found =
      service &&
      changes(service).find(({ change }) =>
        wanted === 'current' ? change.release?.isCurrent : change.id === wanted,
      )
    return found ? { body: found } : notFound
  })
  byId(
    api,
    services,
    known.services,
    (service) =>
      service.id === known.services[0].id
        ? [
            {
              ...hostnameBinding(service, service.placement),
              hostname: `${service.name}.${known.zones[0].domain}`,
              gitOps: null,
            },
          ]
        : [],
    '/hostnames',
  )
  const [checkout] = known.services
  const [orders] = known.postgres
  const [jobs] = known.functions
  const checkoutDatabase = known.postgres.find(({ id }) => id === 'pg-checkout')!
  const savedConnection = (
    id: string,
    name: string,
    sourceType: string,
    source: { id: string; resourceGroupId: string },
    database: { id: string; name: string; resourceGroupId: string },
  ) => ({
    id,
    name,
    sourceResourceType: sourceType,
    sourceResourceId: source.id,
    sourceResourceGroupId: source.resourceGroupId,
    destinationResourceType: 'pole/postgresql',
    destinationResourceId: database.id,
    destinationResourceGroupId: database.resourceGroupId,
    endpointId: 'postgres',
    status: 'Applied',
    suspension: null,
    generation: 1,
    targets: [
      {
        phase: 'Apply',
        status: 'Applied',
        host: `${database.name}.${database.resourceGroupId}.svc`,
        port: 5432,
        failureCode: null,
      },
    ],
    gitOps: null,
  })
  // Another tenant has none of them, so only a request asks for them.
  const saved = () => [
    savedConnection('connection-orders', 'orders-database', 'pole/web-service', checkout, orders),
    savedConnection(
      'connection-shop-jobs',
      'shop-jobs-orders',
      'pole/function-app',
      jobs,
      checkoutDatabase,
    ),
  ]
  api.on('GET', `${v1}/resource-connections`, (request) => ({
    body: listing(
      request,
      (known.services.length ? saved() : []).filter(
        ({ sourceResourceId }) => sourceResourceId === parameter(request, 'sourceResourceId'),
      ),
    ),
  }))
  api.on('GET', `${v1}/resource-connections/endpoints`, (request) => {
    const type = parameter(request, 'resourceType') ?? ''
    const id = parameter(request, 'resourceId')
    const item = running.find((candidate) => candidate.resource.id === id)
    const withSource = Boolean(parameter(request, 'sourceResourceId'))
    return item
      ? {
          body: connectionEndpoints(
            type,
            item.resource,
            endpoints(type, item.resource),
            withSource,
          ),
        }
      : notFound
  })

  // Source builds
  const connections = `${v1}/git-provider-connections`
  api.json('GET', connections, listed.repositories.length ? [gitConnection] : [])
  api.on('GET', new RegExp(`^${connections}/[^/]+/repositories$`), () => ({
    body: {
      items: known.repositories.map(offeredRepository),
      page: 1,
      pageSize: 100,
      hasMore: false,
    },
  }))
  api.on('GET', new RegExp(`^${connections}/[^/]+/repositories/[^/]+/branches$`), () => ({
    body: {
      items: ['main', 'develop'].map((name) => ({
        name,
        commitSha: 'c'.repeat(40),
        isProtected: name === 'main',
      })),
      page: 1,
      pageSize: 100,
      hasMore: false,
    },
  }))
  api.json('GET', `${v1}/source-repositories`, listed.repositories)
  api.json('GET', `${v1}/source-build-configurations`, listed.configurations)
  api.on('GET', `${v1}/source-build-jobs`, (request) => {
    const service = parameter(request, 'webServiceId')
    return {
      body: listing(
        request,
        listed.jobs.filter((job) => !service || job.webServiceId === service),
      ),
    }
  })
  byId(api, `${v1}/source-build-jobs`, known.jobs)
  byId(
    api,
    `${v1}/source-build-jobs`,
    known.jobs,
    (job, request) => {
      const log = buildLog(job, ['Step 1/3 : FROM node:24-alpine', 'Step 2/3 : COPY . .'])
      const after = Number(parameter(request, 'afterSequence') ?? 0)
      return { ...log, entries: log.entries.filter((entry) => entry.sequence > after) }
    },
    '/logs',
  )

  // Managed services
  api.on('GET', `${v1}/postgres`, (request) => ({ body: listing(request, listed.postgres) }))
  byId(api, `${v1}/postgres`, known.postgres)
  deletionConnections(
    api,
    `${v1}/web-services`,
    'pole/web-service',
    known.services,
    checkout,
    orders,
  )
  deletionConnections(api, `${v1}/postgres`, 'pole/postgresql', known.postgres, checkout, orders)
  byId(
    api,
    `${v1}/postgres`,
    known.postgres,
    (cluster) => ({
      username: 'postgres',
      password: 'sandboxSandboxSandbox123',
      connectionString: `Host=${cluster.name}.svc;Port=5432;Database=postgres;Username=postgres;Password=sandboxSandboxSandbox123`,
    }),
    '/connection-string',
  )
  api.json('GET', `${v1}/postgres/supported-versions`, { from: 15, to: 17 })
  api.json(
    'GET',
    `${v1}/postgres/managed-database-candidates`,
    listed.postgres
      .filter((cluster) => cluster.spec.instances > 1)
      .map((cluster) => ({
        id: cluster.id,
        name: cluster.name,
        resourceGroupId: cluster.resourceGroupId,
        isolationScopeId: cluster.placement.isolationScopeId,
        instances: cluster.spec.instances,
        replicationMode: cluster.spec.replicationMode,
      })),
  )
  api.on('GET', `${v1}/redis-services`, (request) => ({ body: listing(request, listed.redis) }))
  byId(api, `${v1}/redis-services`, known.redis)
  deletionConnections(api, `${v1}/redis-services`, 'pole/redis', known.redis, checkout, orders)
  api.on('GET', `${v1}/seaweedfs`, (request) => ({ body: listing(request, listed.seaweedFS) }))
  byId(api, `${v1}/seaweedfs`, known.seaweedFS)
  deletionConnections(api, `${v1}/seaweedfs`, 'pole/seaweedfs', known.seaweedFS, checkout, orders)
  byId(
    api,
    `${v1}/seaweedfs`,
    known.seaweedFS,
    (instance) => known.buckets.filter((bucket) => bucket.seaweedFSId === instance.id),
    '/buckets',
  )
  for (const suffix of ['/credentials', '/buckets/[^/]+/credentials'])
    byId(
      api,
      `${v1}/seaweedfs`,
      known.seaweedFS,
      () => ({ accessKey: 'sandbox-access-key', secretKey: 'sandbox-secret-key' }),
      suffix,
    )
  api.on('GET', `${v1}/seaweedfs/capacity`, (request) => {
    const size = Number(parameter(request, 'sizeGb'))
    const [storageGb, workloadInstances] =
      parameter(request, 'mode') !== 'Replicated'
        ? [size + 2, 4]
        : parameter(request, 'usesExistingPostgres') === 'true'
          ? [3 * size + 3, 12]
          : [3 * size + 6, 15]
    return { body: { storageGb, workloadInstances } }
  })

  // Secrets and domains
  api.on('GET', `${v1}/secrets`, (request) => {
    const owner = parameter(request, 'ownerId')
    const ofOwner = (secret: object) =>
      'managedBy' in secret && (secret.managedBy as { resourceId: string }).resourceId === owner
    return {
      body: cursorListing(request, owner ? known.secrets.filter(ofOwner) : listed.secrets),
    }
  })
  byId(api, `${v1}/secrets`, known.secrets)
  const [database, , unsupplied, managed] = known.secrets
  const [shopJobs] = known.functions
  // Each delivery follows the selected state of the deployments.
  const usedBy = (id: string) =>
    id === database.id
      ? [
          secretUsage(checkout, 'ORDERS_PASSWORD'),
          secretUsage(shopJobs, 'ORDERS_PASSWORD', {
            id: 'binding-shop-jobs',
            name: 'shop-jobs-database',
            consumerType: 'pole/function-app',
          }),
        ]
      : id === unsupplied.id
        ? [secretUsage(checkout)]
        : id === managed.id
          ? [
              secretUsage(
                { id: known.postgres[0].id, placement: known.postgres[0].placement },
                undefined,
                { id: 'binding-owner', consumerType: 'pole/postgresql' },
              ),
            ]
          : []
  const projectionsOf = (secret: (typeof known.secrets)[number]) =>
    usedBy(secret.id).map(({ binding }) =>
      secretProjection(
        [checkout, shopJobs].find(({ id }) => id === binding.consumerId)?.placement ??
          known.postgres[0].placement,
        {
          bindingId: binding.id,
          ...(secret.currentVersion
            ? deliveryOf(state.deployments, secret.currentVersion)
            : { health: 'Failed', failureCode: 'SecretValuesMissing', appliedVersion: null }),
          desiredVersion: secret.currentVersion,
        },
      ),
    )
  byId(api, `${v1}/secrets`, known.secrets, (secret) => usedBy(secret.id), '/usage')
  api.on('GET', `${v1}/secret-bindings`, (request) => ({
    body: cursorListing(
      request,
      known.secrets.flatMap((secret) =>
        usedBy(secret.id)
          .filter(({ binding }) => binding.consumerId === parameter(request, 'consumerId'))
          .map(({ binding }) => ({ secret, binding, projections: projectionsOf(secret) })),
      ),
    ),
  }))
  byId(api, `${v1}/secrets`, known.secrets, projectionsOf, '/projections')
  const [, payments, storefront, ...workers] = known.services
  const zoneAddress = (
    zone: (typeof known.zones)[number],
    service: (typeof known.services)[number],
    changes = {},
    gitOps: (typeof known.zones)[number]['gitOps'] = null,
  ) => {
    const usage = hostnameUsage(service, groupOf(service.resourceGroupId)!)
    const hostname = `${service.name}.${zone.domain}`
    return {
      ...usage,
      gitOps,
      binding: { ...usage.binding, tenantDomainZoneId: zone.id, hostname, ...changes },
    }
  }
  const addressesOf = (zone: (typeof known.zones)[number]) =>
    zone.id === known.zones[0].id
      ? [
          zoneAddress(zone, checkout),
          zoneAddress(zone, payments, {}, known.zones.find(({ gitOps }) => gitOps)?.gitOps),
          zoneAddress(zone, storefront, { relativeName: '@', hostname: zone.domain }),
          ...workers.map((worker) => zoneAddress(zone, worker)),
        ]
      : zone.kind === 'generated'
        ? [checkout, storefront].map((service) =>
            zoneAddress(zone, service, { kind: 'generated', technicalName: null }),
          )
        : []
  api.json(
    'GET',
    `${v1}/domain-zones`,
    listed.zones.map((zone) => ({ ...zone, addressCount: addressesOf(zone).length })),
  )
  byId(api, `${v1}/domain-zones`, known.zones)
  byId(
    api,
    `${v1}/domain-zones`,
    known.zones,
    (zone, request) => listing(request, addressesOf(zone)),
    '/bindings',
  )

  // GitOps
  const sources = `${v1}/gitops/sources`
  api.on('GET', sources, (request) => ({ body: gitOpsListing(request, listed.sources) }))
  byId(api, sources, known.sources)
  const example = (id: string) => known.gitOps.find(({ source }) => source.id === id)
  byId(
    api,
    sources,
    known.sources,
    (source, request) => ({
      ...gitOpsListing(request, example(source.id)?.resources ?? []),
      inventoryRevision: source.inventory.revision,
    }),
    '/resources',
  )
  byId(
    api,
    sources,
    known.sources,
    (source, request) => gitOpsListing(request, example(source.id)?.runs ?? []),
    '/runs',
  )
  byId(
    api,
    sources,
    known.sources,
    (source, request) =>
      gitOpsListing(request, example(source.id)?.operations[idAt(request, 7)] ?? []),
    '/runs/[^/]+/operations',
  )
  byId(
    api,
    sources,
    known.sources,
    (source, request) => gitOpsListing(request, example(source.id)?.plans ?? []),
    '/previews',
  )
  for (const [kind, items] of [
    ['runs', 'runs'],
    ['previews', 'plans'],
  ] as const)
    api.on('GET', new RegExp(`^${sources}/[^/]+/${kind}/[^/]+$`), (request) => {
      const found = example(idAt(request, 5))?.[items].find(({ id }) => id === idAt(request, 7))
      return found ? { body: found } : notFound
    })
  byId(
    api,
    sources,
    known.sources,
    (_, request) =>
      gitOpsListing(
        request,
        known.services
          .filter(
            ({ name }) =>
              parameter(request, 'kind') === 'WebService' && parameter(request, 'name') === name,
          )
          .map((service) => ({
            kind: 'WebService',
            name: service.name,
            resourceId: service.id,
            ownerSourceId: service.gitOps?.sourceId ?? null,
            selectable: !service.gitOps,
            blocker: null,
            presence: 'Active',
            binding: null,
          })),
      ),
    '/adoption-candidates',
  )

  // Backups
  const backups = `${v1}/backups`
  for (const kind of ['destinations', 'policies', 'archives'] as const)
    api.json('GET', `${backups}/${kind}`, listed.backups[kind])
  api.on('GET', `${backups}/operations`, (request) => ({
    body: cursorListing(request, listed.backups.operations),
  }))
  byId(api, `${backups}/destinations`, known.backups.destinations)
  byId(api, `${backups}/policies`, known.backups.policies)
  byId(api, `${backups}/operations`, known.backups.operations)
  byId(
    api,
    `${backups}/archives`,
    known.backups.archives,
    ({ id }) => known.backups.copies[id] ?? [],
    '/backups',
  )

  // Members
  // Their requests name the tenant in the path and send no tenant header.
  api.json('GET', `${v1}/tenants/${alpha.id}/members`, listed.members)
  api.json('GET', `${v1}/tenants/${alpha.id}/invitations`, listed.invitations)
  api.json('GET', `${v1}/tenants/${beta.id}/members`, betaMembers)
  api.json('GET', `${v1}/private-access/grants/manage`, [])

  // Telemetry
  const telemetry = `${v1}/telemetry/destinations`
  api.on('GET', telemetry, (request) => ({
    body: listing(request, listed.telemetry.destinations),
  }))
  byId(api, telemetry, known.telemetry.destinations)
  byId(
    api,
    telemetry,
    known.telemetry.destinations,
    ({ id, usedBy }, request) => ({
      visible: listing(request, known.telemetry.users[id]),
      hiddenUsers: usedBy?.hiddenUsers ?? false,
    }),
    '/users',
  )
  const choices = `${v1}/telemetry/bindings`
  api.on('GET', choices, ({ query }) => {
    const choice = known.telemetry.choices.find(
      ({ resourceType, resourceId }) =>
        resourceType === query.get('resourceType') && resourceId === query.get('resourceId'),
    )
    return choice ? { body: choice } : notFound
  })
  const defaults = `${v1}/telemetry/group-defaults`
  api.on('GET', new RegExp(`^${defaults}/[^/]+$`), (request) => {
    const id = request.path.split('/').at(-1)
    const current = known.telemetry.defaults.find((item) => item.resourceGroupId === id)
    return current
      ? { body: current }
      : {
          ...notFound,
          body: { ...notFound.body, code: 'telemetry.group-default-not-found' },
        }
  })
  byId(api, defaults, known.groups, ({ id }) => known.telemetry.servicesOf(id), '/services')

  // Choices in create forms
  api.json('GET', `${v1}/compute-profiles/available`, [
    availableComputeProfile,
    largerComputeProfile,
  ])
  const { requirements } = state
  api.json(
    'GET',
    `${v1}/cluster`,
    ['complete', 'no-profile'].includes(requirements) ? openCluster : pausedCluster,
  )
  api.json(
    'GET',
    `${v1}/storage-profiles`,
    requirements === 'no-profile' ? [] : [seaweedFSStorageProfile],
  )

  // Activity and search
  const audited = tenantActivity(listed)
  api.on('GET', `${v1}/audit-records`, (request) => ({ body: history(request, audited) }))
  const nameOf = (id: string) =>
    [...running.map(({ resource }) => resource), ...known.groups, ...known.secrets].find(
      (resource) => resource.id === id,
    )?.name ??
    known.zones.find((zone) => zone.id === id)?.domain ??
    known.sources.find((source) => source.id === id)?.repository.displayUrl ??
    id
  api.on('GET', `${v1}/audit-records/resource`, (request) => {
    const id = parameter(request, 'resourceId') ?? ''
    const item = {
      type: parameter(request, 'resourceType') ?? '',
      id,
      name: nameOf(id),
      resourceGroupId: known.groups[0]?.id ?? null,
    }
    return { body: history(request, resourceActivity(item, state.user === 'owner', known)) }
  })
  api.on('GET', `${v1}/search`, (request) => {
    const query = (parameter(request, 'query') ?? '').toLowerCase()
    const hits = [
      ...inventory.map(({ type, resource }) => ({ type, resource, status: deployment.placement })),
      ...listed.groups.map((group) => ({ type: 'pole/resource-group', resource: group })),
      ...listed.secrets.map((secret) => ({ type: 'pole/secret', resource: secret })),
    ].filter(({ resource }) => resource.name.toLowerCase().includes(query))
    return {
      body: listing(
        request,
        hits.map(({ type, resource }) => ({
          resourceTypeId: type,
          sourceType: type,
          sourceId: resource.id,
          title: resource.name,
          ...('resourceGroupId' in resource
            ? {
                resourceGroupId: resource.resourceGroupId,
                resourceGroupName: groupOf(resource.resourceGroupId)?.name ?? null,
              }
            : { resourceGroupId: null, resourceGroupName: null }),
          operationalStatus: null,
        })),
      ),
    }
  })
}

const endpoints = (resourceType: string, resource: object) => {
  if (resourceType === 'pole/web-service')
    // Its named TCP ports, so a worker has none.
    return (resource as WebService).spec.config.portMappings
      .filter(({ name, protocol }) => name && protocol === 'TCP')
      .map(({ name, servicePort }) => endpoint(name, name, 'tcp', servicePort))
  const field = (key: string, displayName: string, value: string) => ({ key, displayName, value })
  // What each provider really publishes, because the console makes variables of it.
  const known: Record<string, ReturnType<typeof endpoint>> = {
    'pole/postgresql': endpoint('postgres', 'PostgreSQL read/write', 'postgresql', 5432, [
      field('database', 'Database', 'postgres'),
    ]),
    'pole/redis': endpoint('redis', 'Redis', 'redis', 6379, [
      field('database', 'Database index', '0'),
    ]),
    'pole/seaweedfs': endpoint('s3', 'S3', 'http', 8333),
  }
  return Object.hasOwn(known, resourceType) ? [known[resourceType]] : []
}
const endpoint = (
  id: string,
  displayName: string,
  protocol: string,
  port: number,
  configuration: { key: string; displayName: string; value: string }[] = [],
) => ({ id, displayName, protocol, transport: 'TCP', port, configuration })

/** What only a platform administrator reads. Its requests carry no tenant. */
export const platformReads = (
  api: FakePoleApi,
  { requirements }: Pick<SandboxState, 'requirements'>,
  resources: SandboxResources,
) => {
  const platform = `${v1}/platform`
  const clusters = requirements === 'no-cluster' ? [] : [sandboxCluster(requirements)]
  api.on('GET', `${platform}/compute-profiles`, ({ query }) => {
    const [pageNumber, pageSize] = [query.get('pageNumber') ?? 1, query.get('pageSize') ?? 50].map(
      Number,
    )
    const from = (pageNumber - 1) * pageSize
    return {
      body: {
        items: sandboxComputeProfiles.slice(from, from + pageSize),
        pageNumber,
        pageSize,
        totalCount: sandboxComputeProfiles.length,
      },
    }
  })
  byId(api, `${platform}/compute-profiles`, sandboxComputeProfiles, (profile) => profile)
  byId(
    api,
    `${platform}/compute-profiles`,
    sandboxComputeProfiles,
    ({ id }) => sandboxComputeProfileUsage[id] ?? { resources: 0, tenants: 0, deletedResources: 0 },
    '/usage',
  )
  api.json('GET', `${platform}/deployment-targets`, clusters)
  api.json(
    'GET',
    `${platform}/storage/storage-classes`,
    sandboxStorageClasses.map((item) => ({ ...item, parameters: {}, metadata: {} })),
  )
  const storageProfiles = [
    { ...storageProfile, allowedResourceTypes: seaweedFSStorageProfile.allowedResourceTypes },
    {
      ...storageProfile,
      id: 'archive',
      technicalName: 'archive',
      displayName: 'Archive HDD',
      description: 'Large volumes that are rarely read.',
      isDefault: false,
      mediaType: 'HDD',
      performanceTier: 'Bulk',
    },
  ]
  api.json('GET', `${platform}/storage/profiles`, storageProfiles)
  byId(
    api,
    `${platform}/storage/profiles`,
    storageProfiles,
    ({ isDefault }) =>
      isDefault
        ? { resources: 24, tenants: 4, deletedResources: 1 }
        : { resources: 0, tenants: 0, deletedResources: 0 },
    '/usage',
  )
  const owner = (resource: { id: string; name: string; resourceGroupId: string }) => ({
    tenantId: alpha.id,
    resourceGroupId: resource.resourceGroupId,
    resourceType: 'pole/postgresql',
    resourceId: resource.id,
    resourceName: resource.name,
  })
  const volumes = resources.postgres.map((cluster) => ({
    name: `pvc-${cluster.id}`,
    capacity: `${cluster.spec.storage}Gi`,
    status: 'Bound',
    storageClassName: 'standard-rwo',
    boundClaimNamespace: `tenant-a-${cluster.resourceGroupId}`,
    boundClaimName: `data-${cluster.name}-1`,
    reclaimPolicy: 'Delete',
    owner: owner(cluster),
  }))
  api.on('GET', `${platform}/storage/observation`, () => ({
    body: {
      deploymentTargetId: deploymentTarget.id,
      connectionVersion: readyCluster.connection.version,
      observationVersion: 1,
      checkedAtUtc: new Date().toISOString(),
      complete: true,
      storageClasses: sandboxStorageClasses,
      persistentVolumes: volumes,
      persistentVolumeClaims: volumes.map((volume) => ({
        name: volume.boundClaimName,
        namespace: volume.boundClaimNamespace,
        capacity: volume.capacity,
        requestedCapacity: volume.capacity,
        status: 'Bound',
        storageClassName: volume.storageClassName,
        volumeName: volume.name,
        owner: volume.owner,
      })),
    },
  }))
  const records = platformActivity()
  api.on('GET', `${platform}/audit-records`, (request) => ({ body: history(request, records) }))
  api.json('GET', `${platform}/audit-records/people`, {
    items: [
      { userId: 'user-ada', email: 'ada@example.com' },
      { userId: 'user-vera', email: 'vera@example.com' },
    ],
    isTruncated: false,
  })
}
