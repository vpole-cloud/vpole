// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Include every server filter. Absent optional scope IDs have one canonical identity.
export const eligibilityKeys = {
  scopes: (groupId: string | undefined) => ['resource-groups', 'scopes', groupId ?? null] as const,
  cluster: ['eligibility', 'deployment-targets', 'cluster'] as const,
  compute: (resourceType: string) => ['eligibility', 'compute-profiles', resourceType] as const,
  storage: (resourceType: string) => ['eligibility', 'storage-profiles', resourceType] as const,
}
