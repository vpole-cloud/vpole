// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PlatformDeploymentTarget } from '../modules/platform/storageTypes'

/** A compute profile as a platform administrator reads it. */
export const computeProfile = {
  id: 'standard',
  technicalName: 'standard',
  displayName: 'Standard',
  description: 'For most applications.',
  resources: {
    requests: { cpuMillis: 250, memoryMi: 256 },
    limits: { cpuMillis: 1000, memoryMi: 1024 },
  },
  architecture: 'Any',
  extendedResources: [],
  allowedResourceTypes: [
    'pole/function-app',
    'pole/postgresql',
    'pole/redis',
    'pole/seaweedfs',
    'pole/web-service',
  ],
  tenantAccess: { kind: 'all-tenants', tenantIds: [] as string[] },
  targetMappings: [
    {
      deploymentTargetId: 'target-1',
      nodeSelector: [],
      requiredNodeAffinity: [],
      preferredNodeAffinity: [],
      tolerations: [],
      runtimeClassName: null,
    },
  ],
  isEnabled: true,
  isDefault: true,
  revision: 1,
  createdAtUtc: '2026-11-01T09:00:00Z',
  updatedAtUtc: '2026-11-01T09:00:00Z',
}

/** The same, with every value that the console shows only partly and never edits. */
export const specialComputeProfile = {
  ...computeProfile,
  id: 'special',
  technicalName: 'special',
  displayName: 'Special',
  isDefault: false,
  revision: 7,
  architecture: 'Arm64',
  extendedResources: [{ name: 'example.com/gpu', quantity: 2 }],
  tenantAccess: { kind: 'selected-tenants', tenantIds: ['tenant-a', 'tenant-b', 'tenant-c'] },
  targetMappings: [
    {
      deploymentTargetId: 'target-1',
      nodeSelector: [{ key: 'disk', value: 'fast' }],
      requiredNodeAffinity: [{ expressions: [{ key: 'zone', operator: 'In', values: ['a'] }] }],
      preferredNodeAffinity: [
        { weight: 10, term: { expressions: [{ key: 'rack', operator: 'Exists', values: [] }] } },
      ],
      tolerations: [
        {
          key: 'gpu',
          operator: 'Exists',
          value: null,
          effect: 'NoSchedule',
          tolerationSeconds: null,
        },
      ],
      runtimeClassName: 'sandboxed',
    },
  ],
}

/** The one cluster while it takes new workloads. */
export const readyCluster: PlatformDeploymentTarget = {
  id: 'target-1',
  technicalName: 'primary',
  displayName: 'Primary cluster',
  enabled: true,
  acceptsWorkloads: true,
  isDefault: true,
  connection: { kind: 'InCluster', version: 1 },
  deletionRequestedAtUtc: null,
  networkPolicy: { readiness: 'EnforcementAttested', reason: 'OperatorAttestedSupported' },
}
