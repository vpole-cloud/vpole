// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { FakePoleApi, HttpMethod, RecordedRequest } from '../ui-tests/support/fakePoleApi'
import {
  defaultIsolationScope,
  operation,
  placement,
  runtimeCell,
  storageProfile,
} from '../ui-tests/support/resources'
import type { Release } from '../ui-tests/support/functions'
import { member } from '../ui-tests/support/members'
import type { ResourceIdentity } from '../src/modules/gitops/types'
import { blockedBy } from './gitOps'
import { sandboxComputeProfiles } from './computeProfiles'
import { answerGitHubSetup, gitHubReturn } from './gitHubSetup'
import { connectedCluster, sandboxCluster } from './platformCluster'
import type { SandboxResources } from './resources'

/** The answer to one write of the console: its method, path below `/api/v1`, status and body. */
export type SandboxWrite = readonly [
  method: HttpMethod,
  path: string,
  status: number,
  body?: (request: RecordedRequest) => unknown,
]

const sent = (request: RecordedRequest) => (request.body ?? {}) as Record<string, unknown>

/** Whether `current` has every value of `next`, which can leave out what only the server sets. */
const covers = (current: unknown, next: unknown): boolean =>
  typeof next === 'object' && next !== null
    ? typeof current === 'object' &&
      current !== null &&
      (!Array.isArray(next) || (current as unknown[]).length === next.length) &&
      Object.entries(next).every(([key, value]) =>
        covers((current as Record<string, unknown>)[key], value),
      )
    : current === next
/** Whether a save sent the settings that the function has already. */
const isSaved = (current: Release['spec'], next: unknown) => {
  const names = (spec: Release['spec']) =>
    Object.values(spec.configuration).flatMap((variables) => Object.keys(variables)).length
  return covers(current, next) && names(current) === names(next as Release['spec'])
}

/** What the creation of a backup destination or policy answers. */
const savedBackup = ({ id, revision }: { id: string; revision: number }) => ({ id, revision })
/** The fields named in `fields` as the request sent them, for an answer that echoes the new values. */
const echo = (request: RecordedRequest, ...fields: string[]) =>
  Object.fromEntries(
    fields.filter((field) => sent(request)[field] !== undefined).map((f) => [f, sent(request)[f]]),
  )

/**
 * The answers to every write the console sends. An answer looks like the server's, but nothing is
 * stored: later reads do not change, and a "created" resource opens as the first typical one.
 * `*` in a path stands for one segment.
 */
export const sandboxWrites = (known: SandboxResources): readonly SandboxWrite[] => {
  const [group] = known.groups
  const [service] = known.services
  const [cluster] = known.postgres
  const [redis] = known.redis
  const [instance] = known.seaweedFS
  const [bucket, deletedBucket] = known.buckets
  const [secret] = known.secrets
  const [zone] = known.zones
  const [source] = known.sources
  const [repository] = known.repositories
  const [configuration] = known.configurations
  const [invited] = known.invitations
  const [destination] = known.backups.destinations
  const [policy] = known.backups.policies
  const [backup] = known.backups.operations

  /** The resource whose ID or, where the server addresses it by name, whose name is in the path. */
  const at = <T extends { id: string; name?: string }>(
    items: readonly T[],
    request: RecordedRequest,
  ) => {
    const segments = request.path.split('/')
    return (
      items.find((item) => segments.includes(item.id)) ??
      items.find((item) => item.name && segments.includes(item.name)) ??
      items[0]
    )
  }
  const updated = <T extends { revision: number }>(item: T) => ({
    ...item,
    revision: item.revision + 1,
  })
  const pending = (id: string) =>
    placement(id, group, { status: 'Pending', desiredGeneration: 2, observedGeneration: 1 })
  const released = (request: RecordedRequest) => {
    const item = at(known.services, request)
    return {
      id: item.id,
      resourceRevision: item.activeRevision + 1,
      releaseId: `${item.id}-release-3`,
      placement: pending(item.id),
    }
  }
  const deployment = (request: RecordedRequest) => pending(at(known.services, request).id)
  const analysis = () => ({
    repositoryId: repository.externalRepositoryId,
    repositoryFullName: repository.repositoryFullName,
    branch: repository.branch,
    commitSha: 'c'.repeat(40),
    analyzedAtUtc: new Date().toISOString(),
    detectedFiles: ['package.json', 'Dockerfile'],
    candidates: [
      {
        candidateKey: 'node',
        kind: 'NodeJs',
        displayName: 'Node.js application',
        sourceRoot: '.',
        manifestPath: 'package.json',
        confidence: 'High',
        signals: ['package.json'],
        warnings: [],
        commands: ['npm ci', 'npm run build'],
        startCommand: 'npm start',
        dockerfilePreview: configuration.recipe.dockerfile,
      },
    ],
  })
  const scheduled = () => ({
    sourceId: source.id,
    generation: source.synchronization.requestedGeneration + 1,
  })
  /** The source with an example plan for every task. */
  const plans = known.gitOps.find((item) => item.plans.length > 1)!
  const planOf = (request: RecordedRequest) =>
    plans.plans.find((plan) => plan.intent === sent(request).intent) ?? plans.plans[0]
  const retained = {
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: '2098-12-25T00:00:00Z',
    deletionDeadlineUtc: '2099-01-01T00:00:00Z',
  }
  const erased = { ...retained, deletionDeadlineUtc: '2026-01-01T00:00:00Z' }
  const restored = {
    lifecycle: 'Active',
    deletionRequestedAtUtc: null,
    deletionDeadlineUtc: null,
  }

  return [
    [
      'POST',
      '/tenants',
      201,
      (r) => ({
        id: 'tenant-a',
        name: 'Alpha',
        role: 'Owner',
        isDefault: false,
        ...echo(r, 'name'),
      }),
    ],
    [
      'POST',
      '/tenants/*/invitations',
      201,
      (r) => ({ ...invited, ...echo(r, 'email', 'role', 'resourceGroupRoles') }),
    ],
    [
      'PUT',
      '/tenants/*/invitations/*',
      200,
      (r) => ({ ...updated(at(known.invitations, r)), ...echo(r, 'role', 'resourceGroupRoles') }),
    ],
    [
      'POST',
      '/tenants/*/invitations/*/resend',
      200,
      (r) => ({ ...updated(at(known.invitations, r)), deliveryStatus: 'Sent' }),
    ],
    [
      'POST',
      '/tenants/*/invitations/*/revoke',
      200,
      (r) => ({ ...updated(at(known.invitations, r)), status: 'Revoked' }),
    ],
    [
      'PUT',
      '/tenants/*/members/*',
      200,
      (r) => ({ ...updated(at(known.members, r)), ...echo(r, 'role', 'resourceGroupRoles') }),
    ],
    ['DELETE', '/tenants/*/members/*', 204],
    ['DELETE', '/private-access/grants/*', 204],
    [
      'POST',
      '/tenant-invitations/preview',
      200,
      () => ({
        tenantName: 'Alpha',
        email: invited.email,
        role: 'Viewer',
        resourceGroupRoles: [],
        expiresAtUtc: invited.expiresAtUtc,
      }),
    ],
    [
      'POST',
      '/tenant-invitations/accept',
      200,
      () => ({ tenantId: 'tenant-a', defaultTenantId: 'tenant-a' }),
    ],
    ['POST', '/tenant-invitations/onboarding', 200, () => ({ setupEmailSent: true })],

    [
      'POST',
      '/resource-groups',
      201,
      (r) => ({ ...group, ...echo(r, 'name', 'description', 'tags') }),
    ],
    [
      'PUT',
      '/resource-groups/*',
      200,
      (r) => ({ ...updated(at(known.groups, r)), ...echo(r, 'name', 'description', 'tags') }),
    ],
    ['DELETE', '/resource-groups/*', 204],
    [
      'POST',
      '/resource-groups/*/isolation-scopes',
      201,
      (r) => ({
        ...defaultIsolationScope(at(known.groups, r)),
        id: 'scope-new',
        isDefault: false,
        ...echo(r, 'name'),
      }),
    ],
    ['DELETE', '/resource-groups/*/isolation-scopes/*', 204],
    [
      'POST',
      '/resource-groups/*/runtime-cells/*/retry',
      202,
      (r) =>
        runtimeCell(defaultIsolationScope(at(known.groups, r)), {
          id: r.path.split('/').at(-2),
          state: 'provisioning',
        }),
    ],
    [
      'POST',
      '/resource-deployments/*/retry',
      202,
      () => operation('pole/web-service', service, group.id, pending(service.id)).deployment,
    ],

    [
      'POST',
      '/function-apps/*/invocations/*:retry',
      202,
      () => ({ invocationId: 'run-failed', nextAttemptNumber: 4 }),
    ],
    ['POST', '/function-apps/*/handlers/*:run', 202, () => ({ invocationId: 'run-by-hand' })],
    [
      'POST',
      '/function-apps/*/redeploy',
      202,
      (r) => {
        const { app } = at(known.functions, r)
        const revisionNumber = app.revision + 1
        return {
          functionAppId: app.id,
          revisionId: `${app.id}-release-${revisionNumber}`,
          revisionNumber,
          placement: pending(app.id),
        }
      },
    ],
    [
      'PUT',
      '/function-apps/*',
      202,
      (r) => {
        const { app, releases } = at(known.functions, r)
        const [{ spec, status }] = releases
        // Equal settings start a new release only as a new attempt after a failed one.
        const same = !sent(r).placement && isSaved(spec, sent(r).spec)
        const revisionNumber = same && status.type !== 'failed' ? app.revision : app.revision + 1
        return {
          functionAppId: app.id,
          revisionId: `${app.id}-release-${revisionNumber}`,
          revisionNumber,
          placement: pending(app.id),
        }
      },
    ],
    [
      'POST',
      '/function-apps',
      202,
      () => {
        const { app } = known.functions[0]
        return {
          functionAppId: app.id,
          revisionId: `${app.id}-release-1`,
          revisionNumber: 1,
          placement: pending(app.id),
        }
      },
    ],
    ['DELETE', '/function-apps/*', 202, (r) => ({ functionAppId: at(known.functions, r).id })],

    ['POST', '/web-services', 202, () => ({ id: service.id, placement: pending(service.id) })],
    [
      'PUT',
      '/web-services/*',
      202,
      (r) => ({
        id: released(r).id,
        resourceRevision: released(r).resourceRevision,
        placement: released(r).placement,
      }),
    ],
    [
      'DELETE',
      '/web-services/*',
      202,
      (r) => ({ id: released(r).id, placement: released(r).placement }),
    ],
    ['POST', '/web-services/*/hostnames', 202, deployment],
    ['DELETE', '/web-services/*/hostnames/*', 202, deployment],
    ['POST', '/web-services/*/redeploy', 202, released],
    ['POST', '/web-services/*/rollback', 202, released],
    [
      'PATCH',
      '/web-services/*/image-tag',
      202,
      (r) => ({ ...released(r), tag: 'stable', ...echo(r, 'tag') }),
    ],
    [
      'POST',
      '/resource-connections',
      202,
      (r) => ({
        id: 'connection-orders',
        name: 'connection',
        endpointId: 'primary',
        generation: 1,
        status: 'Pending',
        ...echo(r, 'name'),
      }),
    ],
    [
      'DELETE',
      '/resource-connections/*',
      202,
      () => ({ id: 'connection-orders', generation: 2, status: 'Deleting' }),
    ],

    // The console follows these addresses, so they lead back here instead of to GitHub. The setup token
    // names the example to show.
    [
      'POST',
      '/git-provider-connections/github/install',
      200,
      () => ({ installUrl: gitHubReturn('accounts', '43'), expiresAtUtc: '2099-01-01T00:00:00Z' }),
    ],
    [
      'POST',
      '/git-provider-connections/github/authorize',
      200,
      () => ({
        authorizeUrl: gitHubReturn('accounts'),
        expiresAtUtc: '2099-01-01T00:00:00Z',
      }),
    ],
    ['DELETE', '/git-provider-connections/*', 204],
    ['POST', '/git-provider-connections/*/repositories/*/analysis', 200, analysis],
    ['POST', '/git-provider-connections/*/repositories/*/links', 201, () => repository],
    ['POST', '/source-repositories/*/reanalyze', 200, analysis],
    ['DELETE', '/source-repositories/*', 204],
    ['POST', '/source-build-configurations', 201, () => configuration],
    ['PUT', '/source-build-configurations/*', 200, () => updated(configuration)],
    ['DELETE', '/source-build-configurations/*', 204],
    ['POST', '/source-build-configurations/*/builds', 202, () => known.jobs[0]],

    ['POST', '/postgres', 202, () => ({ id: cluster.id, placement: pending(cluster.id) })],
    [
      'PUT',
      '/postgres/*',
      202,
      (r) => ({ id: at(known.postgres, r).id, placement: pending(at(known.postgres, r).id) }),
    ],
    [
      'PATCH',
      '/postgres/*/password',
      202,
      (r) => ({ id: at(known.postgres, r).id, placement: pending(at(known.postgres, r).id) }),
    ],
    [
      'DELETE',
      '/postgres/*',
      202,
      (r) => ({ id: at(known.postgres, r).id, placement: pending(at(known.postgres, r).id) }),
    ],
    ['POST', '/redis-services', 202, () => ({ redisId: redis.id, placement: pending(redis.id) })],
    [
      'PUT',
      '/redis-services/*',
      202,
      (r) => ({ id: at(known.redis, r).id, placement: pending(at(known.redis, r).id) }),
    ],
    [
      'DELETE',
      '/redis-services/*',
      202,
      (r) => ({ id: at(known.redis, r).id, placement: pending(at(known.redis, r).id) }),
    ],
    ...['restore', 'erase'].map((operation): SandboxWrite => [
      'POST',
      `/redis-services/*/${operation}`,
      202,
      (r) => ({
        id: at(known.redis, r).id,
        placement: pending(at(known.redis, r).id),
        ...(operation === 'restore' && { lostConnections: { visible: [], hiddenCount: 0 } }),
      }),
    ]),
    [
      'POST',
      '/seaweedfs',
      202,
      () => ({ seaweedFSId: instance.id, placement: pending(instance.id) }),
    ],
    [
      'PUT',
      '/seaweedfs/*',
      202,
      (r) => ({ id: at(known.seaweedFS, r).id, placement: pending(at(known.seaweedFS, r).id) }),
    ],
    [
      'DELETE',
      '/seaweedfs/*',
      202,
      (r) => ({ id: at(known.seaweedFS, r).id, placement: pending(at(known.seaweedFS, r).id) }),
    ],
    [
      'POST',
      '/seaweedfs/*/restore',
      202,
      (r) => ({
        id: at(known.seaweedFS, r).id,
        placement: pending(at(known.seaweedFS, r).id),
        lostConnections: { visible: [], hiddenCount: 0 },
      }),
    ],
    [
      'POST',
      '/seaweedfs/*/erase',
      202,
      (r) => ({ id: at(known.seaweedFS, r).id, placement: pending(at(known.seaweedFS, r).id) }),
    ],
    ['POST', '/seaweedfs/*/buckets', 200, (r) => ({ ...bucket, ...echo(r, 'name') })],
    ['DELETE', '/seaweedfs/*/buckets/*', 200, () => ({ ...updated(bucket), ...retained })],
    [
      'POST',
      '/seaweedfs/*/buckets/*/restore',
      200,
      () => ({ ...updated(deletedBucket), ...restored }),
    ],
    ['POST', '/seaweedfs/*/buckets/*/erase', 200, () => ({ ...updated(deletedBucket), ...erased })],
    ['POST', '/seaweedfs/*/buckets/*/rotate-credentials', 200, () => updated(bucket)],

    ['POST', '/secrets', 201, () => ({ id: secret.id, revision: secret.revision })],
    [
      'PUT',
      '/secrets/*/values',
      200,
      (r) => ({
        id: at(known.secrets, r).id,
        revision: at(known.secrets, r).revision + 1,
      }),
    ],
    [
      'POST',
      '/secrets/*/bindings',
      200,
      (r) => ({
        id: at(known.secrets, r).id,
        revision: at(known.secrets, r).revision + 1,
      }),
    ],
    ['DELETE', '/secrets/*/bindings/*', 204],
    ['DELETE', '/secrets/*', 204],
    ['POST', '/domain-zones', 201, (r) => ({ ...zone, ...echo(r, 'label', 'domain') })],
    ['DELETE', '/domain-zones/*', 204],

    // The server answers a write with neither the delivery nor the users.
    [
      'POST',
      '/telemetry/destinations',
      201,
      (r) => ({
        ...known.telemetry.destinations[0],
        delivery: null,
        usedBy: null,
        ...echo(r, 'name', 'resourceGroupId', 'isolationScopeId', 'settings'),
      }),
    ],
    [
      'PUT',
      '/telemetry/destinations/*',
      200,
      (r) => ({
        ...updated(at(known.telemetry.destinations, r)),
        delivery: null,
        usedBy: null,
        ...echo(r, 'settings'),
      }),
    ],
    ['DELETE', '/telemetry/destinations/*', 204],
    ['PUT', '/telemetry/bindings', 200, () => known.telemetry.choices[0]],
    ['DELETE', '/telemetry/bindings', 204],
    ['PUT', '/telemetry/group-defaults/*', 200, () => known.telemetry.defaults[0]],
    ['DELETE', '/telemetry/group-defaults/*', 204],

    ['POST', '/gitops/sources', 201, () => source],
    ['PUT', '/gitops/sources/*', 200, (r) => updated(at(known.sources, r))],
    ['DELETE', '/gitops/sources/*', 204],
    ['POST', '/gitops/sources/*/sync', 202, scheduled],
    ['POST', '/gitops/sources/*/retry', 202, scheduled],
    [
      'POST',
      '/gitops/sources/*/pause',
      200,
      (r) => ({ ...updated(at(known.sources, r)), activity: 'Paused' }),
    ],
    [
      'POST',
      '/gitops/sources/*/resume',
      200,
      (r) => ({ ...updated(at(known.sources, r)), activity: 'Active' }),
    ],
    ['POST', '/gitops/sources/*/previews', 201, planOf],
    ['POST', '/gitops/sources/*/previews/*/confirm', 202, () => ({ runId: plans.runs[0].id })],

    ['POST', '/backups/destinations', 201, () => savedBackup(destination)],
    ['DELETE', '/backups/destinations/*', 204],
    ['POST', '/backups/policies', 201, () => savedBackup(policy)],
    [
      'PUT',
      '/backups/policies/*',
      200,
      (r) => {
        const { id, revision } = at(known.backups.policies, r)
        return { id, revision: revision + 1 }
      },
    ],
    ['DELETE', '/backups/policies/*', 204],
    ['POST', '/backups/policies/*/runs', 202, () => backup],
    ['POST', '/backups/archives/*/restores', 202, () => ({ ...backup, kind: 'Restore' })],
    ['DELETE', '/backups/archives/*', 204],

    [
      'POST',
      '/platform/compute-profiles',
      201,
      (r) => ({ ...sandboxComputeProfiles[2], ...(sent(r) as object), id: 'medium' }),
    ],
    [
      'PUT',
      '/platform/compute-profiles/*',
      200,
      (r) => {
        const profile = at(sandboxComputeProfiles, r)
        return { ...profile, ...sent(r), revision: profile.revision + 1 }
      },
    ],
    ['DELETE', '/platform/compute-profiles/*', 204],
    ['POST', '/platform/deployment-targets', 201, connectedCluster],
    ['POST', '/platform/deployment-targets/*/validate', 200, () => sandboxCluster('complete')],
    [
      'PUT',
      '/platform/deployment-targets/*/credentials',
      200,
      () => updated(sandboxCluster('no-isolation')),
    ],
    [
      'PUT',
      '/platform/deployment-targets/*/network-policy',
      200,
      () => updated(sandboxCluster('complete')),
    ],
    [
      'PUT',
      '/platform/deployment-targets/*',
      200,
      (r) => ({ ...updated(sandboxCluster('complete')), ...echo(r, 'acceptsWorkloads') }),
    ],
    [
      'POST',
      '/platform/storage/profiles',
      201,
      (r) => ({ ...storageProfile, ...echo(r, 'displayName') }),
    ],
    [
      'PUT',
      '/platform/storage/profiles/*',
      200,
      (r) => ({ ...updated(storageProfile), ...echo(r, 'displayName') }),
    ],
    ['DELETE', '/platform/storage/profiles/*', 204],
    [
      'POST',
      '/platform/tenants/*/owner-recovery',
      200,
      (r) => ({
        tenantId: r.path.split('/')[5],
        email: member('m-1', 'owner@example.com', 'Owner').email,
        result: 'Promoted',
        memberId: 'm-1',
        invitationId: null,
        invitationExpiresAtUtc: null,
        replacedInvitation: false,
        ...echo(r, 'email'),
      }),
    ],
  ]
}

export const answerWrites = (api: FakePoleApi, known: SandboxResources) => {
  for (const [method, path, status, body] of sandboxWrites(known))
    api.on(method, new RegExp(`^/api/v1${path.replaceAll('*', '[^/]+')}$`), (request) =>
      body ? { status, body: body(request) } : { status },
    )
  answerGitHubSetup(api)
  // Other resources use the port of the broker, so it cannot become a worker.
  api.onlyFor(
    'PUT',
    '/api/v1/web-services/mqtt-broker',
    (request) =>
      !(sent(request).spec as { config: { portMappings: unknown[] } }).config.portMappings.length,
    () => ({
      status: 409,
      headers: { 'Content-Type': 'application/problem+json' },
      body: {
        status: 409,
        title: 'Web service change would break a resource connection',
        code: 'web-services.connection-conflict',
        reasonCode: 'EndpointMissing',
      },
    }),
  )
  // A connection that somebody made by hand still uses the cache, so vPole refuses to plan its removal.
  api.onlyFor(
    'POST',
    /^\/api\/v1\/gitops\/sources\/[^/]+\/previews$/,
    (request) => {
      const { resources = [] } = sent(request) as { resources?: { name: string }[] }
      return resources.some(({ name }) => name === 'cache')
    },
    (request) => {
      const [cache] = (sent(request) as { resources: ResourceIdentity[] }).resources
      const { code: reason, resource, blockers } = blockedBy(cache, known.services[0].id)
      const title = 'The requested lifecycle plan is blocked'
      return {
        status: 409,
        headers: { 'Content-Type': 'application/problem+json' },
        body: { status: 409, title, code: 'gitops.preview-blocked', reason, resource, blockers },
      }
    },
  )
}
