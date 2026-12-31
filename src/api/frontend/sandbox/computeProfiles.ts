// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { computeProfile } from '../src/test/computeProfile'

const size = (cpu: [number, number], memory: [number, number]) => ({
  requests: { cpuMillis: cpu[0], memoryMi: memory[0] },
  limits: { cpuMillis: cpu[1], memoryMi: memory[1] },
})
const other = (
  id: string,
  displayName: string,
  resources: typeof computeProfile.resources,
  values: Partial<typeof computeProfile> = {},
) => ({
  ...computeProfile,
  id,
  technicalName: id,
  displayName,
  description: '',
  resources,
  isDefault: false,
  ...values,
})

/** The catalog of the installation, in the order of the server: the default profile, then by name. */
export const sandboxComputeProfiles = [
  computeProfile,
  other('large', 'Large', size([2000, 4000], [4096, 8192]), {
    description: 'For large databases.',
    allowedResourceTypes: ['pole/postgresql', 'pole/web-service'],
    tenantAccess: { kind: 'selected-tenants', tenantIds: ['tenant-a', 'tenant-b', 'tenant-c'] },
  }),
  other('medium', 'Medium', size([500, 1000], [512, 1024]), {
    description: 'For most web services.',
  }),
  other('small', 'Small', size([100, 500], [128, 512])),
  other('trial', 'Trial', size([100, 200], [64, 128]), {
    allowedResourceTypes: ['pole/web-service'],
    isEnabled: false,
  }),
]

/** What uses each profile. Nothing uses the others. */
export const sandboxComputeProfileUsage: Record<
  string,
  { resources: number; tenants: number; deletedResources: number }
> = {
  standard: { resources: 31, tenants: 4, deletedResources: 0 },
  medium: { resources: 12, tenants: 3, deletedResources: 2 },
  large: { resources: 1, tenants: 1, deletedResources: 0 },
}
