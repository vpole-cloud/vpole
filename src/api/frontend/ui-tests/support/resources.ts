// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Resources as the server sends them: every field its DTO requires, so fake answers pass the contract.
// The Vitest fixtures in src/test/fixtures.ts only fill what the console's types need.
import type { ResourceGroup, WebService } from '../../src/types'
import type { FakePoleApi, RecordedRequest } from './fakePoleApi'
import { page } from './world'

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
  path: '/',
  port,
  initialDelaySeconds: 0,
  periodSeconds: 10,
  timeoutSeconds: 1,
  failureThreshold: 3,
  successThreshold: 1,
})

export const webService = (
  id: string,
  group: { id: string; defaultIsolationScopeId: string },
  changes: Partial<WebService> = {},
) => ({
  id,
  name: id,
  resourceGroupId: group.id,
  isolationScopeId: group.defaultIsolationScopeId,
  activeRevision: 1,
  lifecycle: 'Active',
  tags: [] as string[],
  exposure: { mode: 'Private', generatedHostnameLabelPrefix: '' },
  spec: {
    image: { server: 'docker.io', name: 'library/nginx', tag: 'stable' },
    config: {
      environmentVariables: {},
      portMappings: [{ name: 'http', servicePort: 80, targetPort: '80', protocol: 'TCP' }],
    },
    autoscaling: {
      minReplicas: 1,
      maxReplicas: 1,
      metric: { type: 'Cpu', targetAverageUtilization: 80 },
    },
    probes: { startup: probe('80'), liveness: probe('80'), readiness: probe('80') },
  },
  deployments: [
    {
      deploymentId: `${id}-deployment`,
      isolationScopeId: group.defaultIsolationScopeId,
      runtimeCellId: 'cell-1',
      deploymentTargetId: 'target-1',
      desiredGeneration: 1,
      observedGeneration: 1,
      status: 'Applied',
      failureCode: null,
      compute: {
        displayName: 'Small',
        profile: { computeProfileId: 'small', computeProfileRevision: 1 },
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
      isolation: {
        enforcement: 'Enforced',
        readiness: 'Ready',
        reason: '',
        lastCheckedAtUtc: null,
      },
    },
  ],
  ...changes,
})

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
    {
      id: `${group.id}-default`,
      resourceGroupId: group.id,
      name: 'default',
      isDefault: true,
      lifecycle: 'active',
      revision: 1,
      createdAtUtc: created,
      updatedAtUtc: created,
      gitOps: null,
    },
  ])
  api.on('GET', `/api/v1/resource-groups/${group.id}/resources`, (request) => ({
    body: page(
      request,
      services.map((service) => ({
        registrationId: `registration-${service.id}`,
        resourceId: service.id,
        resourceTypeId: 'pole/web-service',
        displayName: service.name,
        owningPluginId: null,
        createdAtUtc: created,
        updatedAtUtc: created,
      })),
    ),
  }))
  api.on('GET', '/api/v1/web-services', (request) => ({ body: page(request, services) }))
  for (const service of services) {
    api.json('GET', `/api/v1/web-services/${service.id}`, service)
    api.json('GET', '/api/v1/resource-connections/endpoints', {
      resourceType: 'pole/web-service',
      resourceId: service.id,
      displayName: service.name,
      availability: 'Available',
      endpoints: [],
      topology: { status: 'Eligible', reasonCode: null },
    })
    for (const deployment of service.deployments)
      api.json('GET', `/api/v1/resource-deployments/${deployment.deploymentId}/observation`, {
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
        },
      })
  }
  const placements = services.flatMap((service) =>
    service.deployments.map((placement) => ({ service, placement })),
  )
  const operations = (request: RecordedRequest) => {
    const items = placements
      .filter(
        ({ service }) =>
          service.id === (request.query.get('resourceId') ?? service.id) &&
          service.resourceGroupId ===
            (request.query.get('resourceGroupId') ?? service.resourceGroupId),
      )
      .map(({ service, placement }) => ({
        deployment: {
          id: placement.deploymentId,
          resourceType: 'pole/web-service',
          resourceId: service.id,
          resourceGroupId: service.resourceGroupId,
          placement,
          createdAtUtc: created,
          updatedAtUtc: created,
        },
        resourceDisplayName: service.name,
        phase: 'Applied',
        attemptCount: 1,
        sinceUtc: created,
        retryable: false,
        retryNotBeforeUtc: null,
        operationGeneration: placement.desiredGeneration,
        targetDisplayName: 'Primary cluster',
      }))
    return {
      body: {
        ...page(request, items),
        counts: { waiting: 0, accepted: 0, running: 0, applied: items.length, failed: 0 },
        checkedAtUtc: created,
      },
    }
  }
  api.on('GET', '/api/v1/resource-deployments/operations', operations)
  api.on('GET', '/api/v1/resource-connections', (request) => ({ body: page(request) }))
  api.json('GET', '/api/v1/secrets', { items: [], nextCursor: null })
  const zone = {
    id: 'zone-1',
    tenantId: 'tenant-a',
    deploymentTargetId: 'target-1',
    label: 'Customer domains',
    domain: 'apps.' + 'customer-'.repeat(4) + 'example.com',
    kind: 'Delegated',
    revision: 1,
    createdAtUtc: created,
    updatedAtUtc: created,
    technicalName: null,
    gitOps: null,
  }
  api.json('GET', '/api/v1/domain-zones', [zone])
  for (const { service, placement } of placements) {
    api.json(
      'GET',
      `/api/v1/web-services/${service.id}/deployments/${placement.deploymentId}/hostnames`,
      [
        {
          id: `${service.id}-hostname`,
          tenantId: zone.tenantId,
          tenantDomainZoneId: zone.id,
          deploymentTargetId: placement.deploymentTargetId,
          resourceType: 'pole/web-service',
          resourceId: service.id,
          resourceDeploymentId: placement.deploymentId,
          relativeName: service.name,
          hostname: `${service.name}.${zone.domain}`,
          kind: 'Custom',
          createdAtUtc: created,
          technicalName: null,
          gitOps: null,
        },
      ],
    )
    api.on('GET', `/api/v1/web-services/${service.id}/releases`, (request) => ({
      body: {
        activeRevision: service.activeRevision,
        releases: page(request, [serviceRelease(service)]),
      },
    }))
  }
  api.json('GET', '/api/v1/compute-profiles/available', [])
  api.json('GET', '/api/v1/deployment-targets/available', [])
  api.json('GET', '/api/v1/source-build-configurations', [])
  api.json('GET', '/api/v1/source-repositories', [])
  api.on('GET', '/api/v1/source-build-jobs', (request) => ({ body: page(request) }))
}

/** One release of `service` to its first placement; `changes` vary the action and outcome. */
export const serviceRelease = (service: Service, changes: Record<string, unknown> = {}) => {
  const placement = service.deployments[0]
  return {
    id: `${service.id}-release-1`,
    resourceRevision: service.activeRevision,
    action: 'Deploy',
    outcome: 'Succeeded',
    actorUserId: 'user-ada',
    actorEmail: 'ada@example.com',
    requestedAtUtc: created,
    completedAtUtc: created,
    failureMessage: null,
    traceId: '4bf92f3577b34da6a3ce929d0e0e4736',
    correlationId: null,
    provenance: {
      source: 'Manual',
      commitSha: null,
      buildUrl: null,
      imageDigest: 'sha256:' + 'e'.repeat(64),
      previousImageTag: null,
      newImageTag: service.spec.image?.tag ?? 'stable',
      actorType: 'User',
      deploymentTokenId: null,
      deploymentTokenName: null,
    },
    deployments: [
      {
        resourceDeploymentId: placement.deploymentId,
        deploymentTargetId: placement.deploymentTargetId,
        resourceRevision: service.activeRevision,
        deploymentGeneration: placement.desiredGeneration,
        operation: 'Apply',
        outcome: 'Succeeded',
        completedAtUtc: created,
        failureCode: null,
        failureMessage: null,
      },
    ],
    spec: service.spec,
    ...changes,
  }
}
