// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Resources as the server sends them: every field its DTO requires, so fake answers pass the contract.
// The Vitest fixtures in src/test/fixtures.ts only fill what the console's types need.
import { runtimeDiagnostics, runtimeInstance, runtimeLogStream } from './runtime'
import type {
  ResourceGroup,
  WebService,
  WebServiceDeployment,
  WebServiceSpec,
} from '../../src/types'
import type { FakePoleApi, RecordedRequest } from './fakePoleApi'
import { member } from './members'
import { alpha, page } from './world'

const created = '2026-11-01T09:00:00Z'

export const resourceGroup = (id: string, changes: Partial<ResourceGroup> = {}) => ({
  id,
  name: id,
  description: '',
  defaultIsolationScopeId: `${id}-default`,
  // Resource groups report their lifecycle in lower case.
  lifecycle: 'active',
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  resourceCount: 0,
  tags: [] as string[],
  ...changes,
})

const probe = (port: string) => ({
  http: { path: '/', port },
  initialDelaySeconds: 0,
  periodSeconds: 10,
  timeoutSeconds: 1,
  failureThreshold: 3,
  successThreshold: 1,
})

/** Where a resource runs: one applied deployment on the primary target. */
export const placement = (
  id: string,
  group: { defaultIsolationScopeId: string },
  changes: Record<string, unknown> = {},
) => ({
  deploymentId: `${id}-deployment`,
  isolationScopeId: group.defaultIsolationScopeId,
  runtimeCellId: 'cell-1',
  desiredGeneration: 1,
  observedGeneration: 1,
  status: 'Applied',
  failureCode: null,
  compute: {
    displayName: 'Small',
    profile: { computeProfileId: 'small' },
    requests: { cpuMillis: 100, memoryMi: 128 },
    limits: { cpuMillis: 200, memoryMi: 256 },
    extendedResources: [],
  },
  endpoints: [],
  resourceRevision: 1,
  fixedReplicas: 1,
  ingress: null,
  deploymentRevision: 1,
  desiredOperation: 'Apply',
  failedAttempts: 0,
  retryable: false,
  retryNotBeforeUtc: null,
  isolation: {
    enforcement: 'Enforced',
    readiness: 'Ready',
    reason: '',
    lastCheckedAtUtc: null,
  },
  ...changes,
})

export const webService = (
  id: string,
  group: { id: string; defaultIsolationScopeId: string },
  changes: Partial<Omit<WebService, 'placement'>> & {
    placement?: WebServiceDeployment | ReturnType<typeof placement>
  } = {},
) => ({
  id,
  name: id,
  resourceGroupId: group.id,
  isolationScopeId: group.defaultIsolationScopeId,
  activeRevision: 1,
  configurationRevision: 1,
  lifecycle: 'Active',
  tags: [] as string[],
  exposure: { mode: 'Private', generatedHostnameLabelPrefix: '' },
  spec: {
    image: { server: 'docker.io', name: 'library/nginx', tag: 'stable' },
    config: {
      environmentVariables: {},
      portMappings: [{ name: 'http', servicePort: 80, targetPort: '80', protocol: 'TCP' }],
    },
    internetAccess: false,
    metrics: null,
    autoscaling: {
      minReplicas: 1,
      maxReplicas: 1,
      metric: { type: 'Cpu', targetAverageUtilization: 80 },
    },
    probes: { startup: probe('80'), liveness: probe('80'), readiness: probe('80') },
  } as WebServiceSpec,
  placement: placement(id, group),
  ...changes,
})

/** An applied deployment operation, as the operations page lists it. */
export const operation = (
  resourceType: string,
  resource: { id: string; name: string },
  resourceGroupId: string,
  deployment: { deploymentId: string; desiredGeneration: number },
  changes: Record<string, unknown> = {},
) => ({
  deployment: {
    id: deployment.deploymentId,
    resourceType,
    resourceId: resource.id,
    resourceGroupId,
    placement: deployment,
    createdAtUtc: created,
    updatedAtUtc: created,
  },
  resourceDisplayName: resource.name,
  phase: 'Applied',
  attemptCount: 1,
  sinceUtc: created,
  retryable: false,
  retryNotBeforeUtc: null,
  operationGeneration: deployment.desiredGeneration,
  ...changes,
})

const operationsPage = (request: RecordedRequest, items: ReturnType<typeof operation>[]) => ({
  body: {
    ...page(request, items),
    counts: { waiting: 0, accepted: 0, running: 0, applied: items.length, retrying: 0, failed: 0 },
    checkedAtUtc: created,
  },
})

/** What the target reports about a deployment: one ready replica unless `workload` says otherwise. */
export const observation = (
  deployment: { deploymentId: string; deploymentRevision?: number; desiredGeneration: number },
  workload: Record<string, unknown> = {},
) => ({
  deploymentId: deployment.deploymentId,
  deploymentRevision: deployment.deploymentRevision,
  desiredGeneration: deployment.desiredGeneration,
  checkedAtUtc: created,
  observationVersion: 1,
  observation: {
    kind: 'Observed',
    ready: true,
    rolloutCurrent: true,
    desiredReplicas: 1,
    currentReplicas: 1,
    updatedReplicas: 1,
    readyReplicas: 1,
    availableReplicas: 1,
    podsTruncated: false,
    pods: [],
    events: [],
    eventsUnavailableReason: null,
    ...workload,
  },
})

/** The endpoints a resource offers to connections. */
export const connectionEndpoints = (
  resourceType: string,
  resource: { id: string; name: string },
  endpoints: unknown[],
  /** Whether the request names a source; the server compares places only then. */
  withSource = true,
) => ({
  resourceType,
  resourceId: resource.id,
  displayName: resource.name,
  availability: 'Supported',
  endpoints,
  topology: { status: withSource ? 'Eligible' : 'NotEvaluated', reasonCode: null },
})

/** The isolation scope every group starts with. */
export const defaultIsolationScope = (group: { id: string }) => ({
  id: `${group.id}-default`,
  resourceGroupId: group.id,
  name: 'default',
  isDefault: true,
  lifecycle: 'active',
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  gitOps: null,
})

const kinds: Record<string, string> = {
  'pole/web-service': 'WebService',
  'pole/function-app': 'FunctionApp',
  'pole/postgresql': 'PostgresCluster',
  'pole/redis': 'RedisService',
  'pole/seaweedfs': 'SeaweedFSService',
}

/** The namespace of an isolation scope. */
export const runtimeCell = (
  scope: { id: string; resourceGroupId: string },
  changes: Record<string, unknown> = {},
) => ({
  id: `cell-${scope.id}`,
  resourceGroupId: scope.resourceGroupId,
  isolationScopeId: scope.id,
  kubernetesNamespace: `pole-t-alpha-is-${scope.id}`,
  desiredGeneration: 1,
  observedGeneration: 1,
  state: 'ready',
  failureCode: null,
  retryNotBeforeUtc: null,
  createdAtUtc: created,
  updatedAtUtc: created,
  ...changes,
})

/** The state of a deployment, as the resources of a group carry it. */
export const deploymentOf = (from: {
  deploymentId: string
  deploymentRevision?: number
  isolationScopeId?: string | null
  desiredOperation?: string
  status: string
  failureCode?: string | null
  desiredGeneration: number
  observedGeneration: number
  failedAttempts?: number
  retryable?: boolean
  retryNotBeforeUtc?: string | null
}) => ({
  deploymentId: from.deploymentId,
  deploymentRevision: from.deploymentRevision ?? 1,
  isolationScopeId: from.isolationScopeId ?? '',
  desiredOperation: from.desiredOperation ?? 'Apply',
  status: from.status,
  failureCode: from.failureCode ?? null,
  desiredGeneration: from.desiredGeneration,
  observedGeneration: from.observedGeneration,
  failedAttempts: from.failedAttempts ?? 0,
  retryable: from.retryable ?? false,
  retryNotBeforeUtc: from.retryNotBeforeUtc ?? null,
})

/** A resource as its group lists it. */
export const registration = (
  resourceTypeId: string,
  resource: { id: string; name: string },
  deployed?: Parameters<typeof deploymentOf>[0],
  keptUntilUtc: string | null = null,
) => ({
  registrationId: `registration-${resource.id}`,
  resourceId: resource.id,
  resourceTypeId,
  kind: kinds[resourceTypeId] ?? null,
  displayName: resource.name,
  owningPluginId: null,
  createdAtUtc: created,
  updatedAtUtc: created,
  deployment: deployed ? deploymentOf(deployed) : null,
  keptUntilUtc,
})

/**
 * Healthy runtime state of a resource: its operations, connection endpoints and each placement's
 * observation.
 */
export const running = (
  api: FakePoleApi,
  resourceType: string,
  resource: { id: string; name: string },
  resourceGroupId: string,
  placements: (ReturnType<typeof placement> | WebServiceDeployment)[],
  endpoints: unknown[] = [],
) => {
  api.onlyFor(
    'GET',
    '/api/v1/resource-deployments/operations',
    (request) => request.query.get('resourceId') === resource.id,
    (request) =>
      operationsPage(
        request,
        placements.map((deployment) =>
          operation(resourceType, resource, resourceGroupId, deployment),
        ),
      ),
  )
  api.onlyFor(
    'GET',
    '/api/v1/resource-connections/endpoints',
    (request) => request.query.get('resourceId') === resource.id,
    (request) => ({
      body: connectionEndpoints(
        resourceType,
        resource,
        endpoints,
        request.query.has('sourceResourceId'),
      ),
    }),
  )
  for (const deployment of placements)
    api.json(
      'GET',
      `/api/v1/resource-deployments/${deployment.deploymentId}/observation`,
      observation(deployment),
    )
}

type Group = ReturnType<typeof resourceGroup>
type Service = ReturnType<typeof webService>

/**
 * Everything the web service and resource group workspaces read for one healthy service: its
 * group, deployment observation, endpoints and (empty) source builds.
 */
export const serviceWorkspace = (api: FakePoleApi, group: Group, services: Service[]) => {
  api.on('GET', '/api/v1/resource-groups', (request) => ({ body: page(request, [group]) }))
  api.json('GET', `/api/v1/resource-groups/${group.id}`, group)
  api.json('GET', `/api/v1/resource-groups/${group.id}/isolation-scopes`, [
    defaultIsolationScope(group),
  ])
  api.on('GET', `/api/v1/resource-groups/${group.id}/resources`, (request) => ({
    body: page(
      request,
      services.map((service) => registration('pole/web-service', service, service.placement)),
    ),
  }))
  api.on('GET', `/api/v1/resource-groups/${group.id}/connections`, (request) => ({
    body: page(request),
  }))
  api.json('GET', `/api/v1/resource-groups/${group.id}/runtime-cells`, [
    runtimeCell(defaultIsolationScope(group)),
  ])
  api.on('GET', '/api/v1/resource-deployments/observations', (request) => ({
    body: request.query.getAll('deploymentId').flatMap((id) => {
      const found = services.find(({ placement }) => placement.deploymentId === id)
      return found ? [observation(found.placement)] : []
    }),
  }))
  api.on('GET', '/api/v1/web-services', (request) => ({ body: page(request, services) }))
  for (const service of services) {
    api.json('GET', `/api/v1/web-services/${service.id}`, service)
    api.json('GET', `/api/v1/web-services/${service.name}/deletion`, {
      confirmation: null,
      visible: [],
      hiddenCount: 0,
    })
    running(api, 'pole/web-service', service, service.resourceGroupId, [service.placement])
  }
  const items = services.map((service) =>
    operation('pole/web-service', service, service.resourceGroupId, service.placement),
  )
  api.on('GET', '/api/v1/resource-deployments/operations', (request) =>
    operationsPage(
      request,
      items.filter(
        ({ deployment }) =>
          deployment.resourceId === (request.query.get('resourceId') ?? deployment.resourceId) &&
          deployment.resourceGroupId ===
            (request.query.get('resourceGroupId') ?? deployment.resourceGroupId),
      ),
    ),
  )
  api.on('GET', '/api/v1/resource-connections', (request) => ({ body: page(request) }))
  api.json('GET', '/api/v1/secrets', { items: [], nextCursor: null })
  api.json('GET', '/api/v1/secret-bindings', { items: [], nextCursor: null })
  api.json('GET', '/api/v1/domain-zones', [listedZone(domainZone)])
  for (const service of services) {
    api.json('GET', `/api/v1/web-services/${service.id}/hostnames`, [
      { ...hostnameBinding(service, service.placement), gitOps: null },
    ])
    oneRelease(api, service)
    writesLogs(api, 'pole/web-service', service)
  }
  api.on('GET', '/api/v1/audit-records/resource', (request) => {
    const id = request.query.get('resourceId')
    const service = services.find((item) => item.id === id)
    const items = service
      ? [auditRecord(service)]
      : id === group.id
        ? [groupAuditRecord(group)]
        : id === domainZone.id
          ? [domainZoneAuditRecord]
          : []
    return { body: auditPage(items) }
  })
  tenantMembers(api)
  api.json('GET', '/api/v1/compute-profiles/available', [])
  api.json('GET', '/api/v1/source-build-configurations', [])
  api.json('GET', '/api/v1/source-repositories', [])
  api.on('GET', '/api/v1/source-build-jobs', (request) => ({ body: page(request) }))
}

/** Two running instances whose log holds a few lines. */
export const writesLogs = (
  api: FakePoleApi,
  resourceType: string,
  { id, name, placement }: Pick<Service, 'id' | 'name' | 'placement'>,
) => {
  const path = `/api/v1/resource-deployments/${placement.deploymentId}`
  const containers = [{ name, kind: 'Application', previousAvailable: false }]
  api.json('GET', `${path}/diagnostics`, {
    ...runtimeDiagnostics(resourceType, id, placement, {
      kind: 'Available',
      instances: [1, 2].map((number) =>
        runtimeInstance(`${name}-${number}`, containers, `pod-uid-${number}`),
      ),
      instancesTruncated: false,
      events: [],
      eventsTruncated: false,
      eventsUnavailableReason: null,
    }),
    deploymentRevision: placement.deploymentRevision,
    desiredGeneration: placement.desiredGeneration,
  })
  api.on('GET', `${path}/runtime-logs`, () => ({
    headers: { 'Content-Type': 'application/x-ndjson' },
    text: runtimeLogStream('2026-12-26T20:41:07.000000000Z Listening on port 80\n', 'StreamEnded'),
  }))
}

/** The deployments of a service that has only its first release. */
export const oneRelease = (api: FakePoleApi, service: Service) => {
  api.json('GET', `/api/v1/web-services/${service.id}/changes`, {
    items: [serviceChange(service)],
    nextCursor: null,
    buildsIncluded: true,
  })
  api.json('GET', `/api/v1/web-services/${service.id}/changes/current`, {
    change: serviceChange(service),
    buildsIncluded: true,
    externalSource: null,
    externalBuildUrl: null,
    variableCount: 0,
    portCount: 1,
    deploymentId: service.placement.deploymentId,
    deploymentGeneration: service.placement.desiredGeneration,
    traceId: null,
    correlationId: null,
  })
}

/** The release that `service` runs, as its list of deployments shows it. */
export const serviceChange = (service: Service, changes: Record<string, unknown> = {}) => ({
  id: `${service.id}-release-${service.activeRevision}`,
  action: 'Create',
  occurredAtUtc: created,
  actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
  commit: null,
  stoppedAt: null,
  failure: null,
  build: null,
  release: {
    id: `${service.id}-release-${service.activeRevision}`,
    revision: service.activeRevision,
    outcome: 'Succeeded',
    isCurrent: true,
    requestedAtUtc: created,
    completedAtUtc: created,
    image: service.spec.image && { ...service.spec.image, digest: null },
    changes: null,
    rollback: 'CurrentRelease',
  },
  ...changes,
})

export const postgresCluster = (
  id: string,
  group: Group,
  changes: Record<string, unknown> = {},
) => ({
  id,
  name: id,
  resourceGroupId: group.id,
  revision: 1,
  lifecycle: 'Active',
  spec: {
    instances: 1,
    storage: 10,
    storageProfileId: 'standard',
    version: 17,
    replicationMode: 'Asynchronous',
  },
  deletionRequestedAtUtc: null,
  deletionDeadlineUtc: null,
  placement: placement(id, group),
  gitOps: null,
  ...changes,
})

export const redisService = (id: string, group: Group, changes: Record<string, unknown> = {}) => ({
  id,
  name: id,
  resourceGroupId: group.id,
  spec: { storage: { sizeGb: 5, storageProfileId: 'standard' } },
  tags: [] as string[],
  placement: placement(id, group),
  revision: 1,
  lifecycle: 'Active',
  deletionRequestedAtUtc: null,
  deletionDeadlineUtc: null,
  gitOps: null,
  ...changes,
})

export const domainZone = {
  id: 'zone-1',
  tenantId: 'tenant-a',
  label: 'Customer domains',
  domain: 'apps.' + 'customer-'.repeat(4) + 'example.com',
  kind: 'managed-reservation',
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  technicalName: 'customer-domains',
  gitOps: null,
}
/** A zone as the list has it, with the number of its addresses. */
export const listedZone = <Zone extends object>(zone: Zone, addressCount = 1) => ({
  ...zone,
  addressCount,
})

/** A hostname a web service placement claims in `domainZone`. */
export const hostnameBinding = (
  service: { id: string; name: string },
  deployment: { deploymentId: string },
) => ({
  id: `${service.id}-hostname`,
  tenantId: domainZone.tenantId,
  tenantDomainZoneId: domainZone.id,
  resourceType: 'pole/web-service',
  resourceId: service.id,
  resourceDeploymentId: deployment.deploymentId,
  relativeName: service.name,
  hostname: `${service.name}.${domainZone.domain}`,
  kind: 'custom',
  createdAtUtc: created,
  technicalName: `${service.name}-address`,
})

/** `hostnameBinding` as the zone lists it, with the web service that claims it. */
export const hostnameUsage = (service: Service, group: { id: string }) => {
  const deployment = service.placement
  return {
    binding: hostnameBinding(service, deployment),
    resourceDisplayName: service.name,
    resourceGroupId: group.id,
    placement: deployment,
    gitOps: null,
  }
}

const targetCapabilities = {
  canGet: true,
  canCreate: true,
  canUpdate: true,
  canPatch: true,
  canDelete: true,
}

/** A healthy target as the platform administration API returns it. */
export const deploymentTarget = {
  id: 'target-1',
  displayName: 'Primary cluster in europe-west with a long display name',
  clusterIdentity: 'cluster-' + 'f'.repeat(32),
  connection: { kind: 'InCluster', version: 1 },
  health: {
    status: 'Healthy',
    lastCheckedAtUtc: '2026-11-01T09:00:00Z',
    lastHealthyAtUtc: '2026-11-01T09:00:00Z',
    failureCode: null,
    failureMessage: null,
  },
  capabilities: {
    isKnown: true,
    observedAtUtc: '2026-11-01T09:00:00Z',
    kubernetesVersion: 'v1.34.1',
    namespace: targetCapabilities,
    networkPolicy: targetCapabilities,
  },
  workloadConfiguration: {
    revision: 1,
    ingress: {
      ingressClassName: 'traefik',
      clusterIssuerName: 'letsencrypt',
      publicBaseDomain: null,
    },
    networkSources: { entries: {} },
    networkDestinations: { entries: {} },
  },
  revision: 1,
  enabled: true,
  acceptsWorkloads: true,
  deletionRequestedAtUtc: null,
  isDefault: true,
  createdAtUtc: '2026-11-01T09:00:00Z',
  updatedAtUtc: '2026-11-01T09:00:00Z',
  technicalName: 'primary',
  networkPolicy: {
    enforcement: 'Supported',
    readiness: 'EnforcementAttested',
    reason: 'OperatorAttestedSupported',
    lastCheckedAtUtc: null,
    evidenceSource: 'OperatorAttestation',
    overrideEnabled: false,
    enforcedFromPodStart: false,
  },
}

export const storageProfile = {
  id: 'standard',
  technicalName: 'standard',
  displayName: 'Standard SSD',
  description: 'Replicated network storage for databases and caches.',
  mediaType: 'SSD',
  performanceTier: 'Standard',
  isEnabled: true,
  isDefault: true,
  targetMappings: [{ deploymentTargetId: 'target-1', storageClassName: 'standard-rwo' }],
  allowedResourceTypes: ['pole/postgresql', 'pole/redis'],
  tenantAccess: { mode: 'AllTenants', tenantIds: [] as string[] },
  sizeLimits: { minSizeGb: 1, maxSizeGb: 500 },
  revision: 1,
}

/** A compute profile as it is offered to a tenant. */
export const availableComputeProfile = {
  id: 'small',
  technicalName: 'small',
  displayName: 'Small',
  description: '',
  resources: {
    requests: { cpuMillis: 100, memoryMi: 128 },
    limits: { cpuMillis: 200, memoryMi: 256 },
  },
  architecture: 'amd64',
  extendedResources: [],
  isDefault: true,
  revision: 1,
}

/** Another choice, for a resource that uses the first one. */
export const largerComputeProfile = {
  ...availableComputeProfile,
  id: 'medium',
  technicalName: 'medium',
  displayName: 'Medium',
  isDefault: false,
  resources: {
    requests: { cpuMillis: 500, memoryMi: 512 },
    limits: { cpuMillis: 500, memoryMi: 512 },
  },
}

/** `storageProfile` as it is offered to a tenant. */
export const availableStorageProfile = {
  id: storageProfile.id,
  technicalName: storageProfile.technicalName,
  displayName: storageProfile.displayName,
  description: storageProfile.description,
  mediaType: storageProfile.mediaType,
  performanceTier: storageProfile.performanceTier,
  isDefault: storageProfile.isDefault,
  allowedResourceTypes: storageProfile.allowedResourceTypes,
  sizeLimits: storageProfile.sizeLimits,
  revision: storageProfile.revision,
}

/** An isolation scope created in `group`; scope records appear on the group's timeline. */
export const groupAuditRecord = (group: { id: string; name: string }) => ({
  id: `${group.id}-audit-1`,
  actionId: 'pole/resource-group.isolation-scope-created',
  occurredAtUtc: created,
  actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
  subjects: [
    { type: 'pole/resource-group', id: group.id, name: group.name, resourceGroupId: group.id },
    {
      type: 'pole/isolation-scope',
      id: `${group.id}-scope`,
      name: 'edge-' + 'regional-'.repeat(3) + 'scope',
      resourceGroupId: group.id,
    },
  ],
  changes: [],
  visibility: 'ResourceReaders',
  requestContext: null,
})

/** The reservation of `domainZone`, with its long domain as a recorded value. */
export const domainZoneAuditRecord = {
  id: `${domainZone.id}-audit-1`,
  actionId: 'pole/domain-zone.created',
  occurredAtUtc: created,
  actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
  subjects: [
    { type: 'pole/domain-zone', id: domainZone.id, name: domainZone.domain, resourceGroupId: null },
  ],
  changes: [
    { field: 'domain', values: { before: null, after: domainZone.domain } },
    { field: 'label', values: { before: null, after: domainZone.label } },
  ],
  visibility: 'ResourceReaders',
  requestContext: null,
}

/** A page of audit records of an installation with the default retention time. */
export const auditPage = (items: readonly unknown[], nextCursor: string | null = null) => ({
  items,
  nextCursor,
  retentionDays: 365,
})

/** The members of Alpha, who give the people in the activity their short names. */
export const tenantMembers = (api: FakePoleApi) =>
  api.json('GET', `/api/v1/tenants/${alpha.id}/members`, [
    { ...member('m-ada', 'ada@example.com', 'Owner'), userId: 'user-ada' },
  ])

/** An accepted image tag change of `service` by ada; `changes` vary the action, actor or fields. */
export const auditRecord = (
  service: { id: string; name: string; resourceGroupId: string },
  changes: Record<string, unknown> = {},
) => ({
  id: `${service.id}-audit-1`,
  actionId: 'pole/web-service.image-tag-changed',
  occurredAtUtc: created,
  actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
  subjects: [
    {
      type: 'pole/web-service',
      id: service.id,
      name: service.name,
      resourceGroupId: service.resourceGroupId,
    },
  ],
  changes: [
    { field: 'image.tag', values: { before: '1.27', after: '1.28' } },
    { field: 'environmentVariables', values: null },
  ],
  visibility: 'ResourceReaders',
  requestContext: null,
  ...changes,
})
