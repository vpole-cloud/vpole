// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { alpha } from './world'

const created = '2026-11-01T09:00:00Z'

export const tenantSecret = (
  id: string,
  group: { id: string; defaultIsolationScopeId: string },
  changes: Record<string, unknown> = {},
) => ({
  id,
  tenantId: alpha.id,
  resourceGroupId: group.id,
  isolationScopeId: group.defaultIsolationScopeId,
  name: id,
  purpose: 'Generic',
  keyNames: ['DATABASE_PASSWORD'],
  currentVersion: 1,
  revision: 1,
  lifecycle: 'Active',
  createdAtUtc: created,
  updatedAtUtc: created,
  missingValueKeys: [] as string[],
  ...changes,
})
type TenantSecret = ReturnType<typeof tenantSecret>

/** Every deployment of `service` gets DATABASE_PASSWORD under the name `variable`, or all keys without one. */
export const secretUsage = (
  service: { id: string; deployments: readonly { deploymentId: string }[] },
  variable?: string,
  changes: Record<string, unknown> = {},
) => ({
  binding: {
    id: 'binding-1',
    consumerType: 'pole/web-service',
    consumerId: service.id,
    usage: 'Runtime',
    allDeployments: true,
    deploymentIds: [] as string[],
    keyMappings: (variable ? { DATABASE_PASSWORD: variable } : {}) as Record<string, string>,
    ...changes,
  },
  affectedDeploymentIds: service.deployments.map((deployment) => deployment.deploymentId),
})

/** The copy of a Secret that `deployment` reads, current unless `changes` say otherwise. */
export const secretProjection = (
  deployment: { deploymentId: string; deploymentTargetId: string },
  changes: Record<string, unknown> = {},
) => ({
  resourceDeploymentId: deployment.deploymentId,
  bindingId: 'binding-1',
  deploymentTargetId: deployment.deploymentTargetId,
  desiredVersion: 1,
  appliedVersion: 1,
  health: 'Ready',
  lastAttemptAtUtc: created,
  failureCode: null as string | null,
  ...changes,
})

/** A rotation by ada: the version is the only stored value; key names are recorded by name. */
export const secretRotationRecord = (secret: TenantSecret) => ({
  id: `${secret.id}-audit-1`,
  actionId: 'pole/secret.rotated',
  occurredAtUtc: created,
  actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
  subjects: [
    {
      type: 'pole/secret',
      id: secret.id,
      name: secret.name,
      resourceGroupId: secret.resourceGroupId,
    },
  ],
  changes: [
    { field: 'version', values: { before: '2', after: '3' } },
    { field: 'keyNames', values: null },
  ],
  visibility: 'ResourceReaders',
  requestContext: null,
})
