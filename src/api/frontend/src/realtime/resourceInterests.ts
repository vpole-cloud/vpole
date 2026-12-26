// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { RealtimeSubscription } from './types'

export const groupInterests = (tenantId?: string, groupId?: string): RealtimeSubscription[] => [
  { topic: 'resource-groups', tenantId, resourceId: groupId },
  // Registry resourceId is a logical workload ID, never a group ID.
  { topic: 'workspace-inventory', tenantId },
]
/** What changes the resources of a group, their deployments and their connections. */
export const groupContentInterests = (
  tenantId?: string,
  groupId?: string,
): RealtimeSubscription[] => [
  ...groupInterests(tenantId, groupId),
  { topic: 'operations', tenantId },
  { topic: 'resource-connections', tenantId },
]
export const resourceInterests = (
  topic: 'postgres' | 'redis' | 'seaweedfs',
  tenantId?: string,
  resourceId?: string,
): RealtimeSubscription[] => [
  { topic, tenantId, resourceId },
  { topic: 'workspace-inventory', tenantId },
  ...(resourceId ? [{ topic: 'operations' as const, tenantId, resourceId }] : []),
]
export function operationInterests(
  tenantId?: string,
  resourceType?: string,
  resourceId?: string,
): RealtimeSubscription[] | undefined {
  const topics = {
    'pole/web-service': 'web-services',
    'pole/postgresql': 'postgres',
    'pole/redis': 'redis',
    'pole/seaweedfs': 'seaweedfs',
  } as const
  if (resourceType && !Object.hasOwn(topics, resourceType)) return undefined
  const providers = resourceType
    ? [topics[resourceType as keyof typeof topics]]
    : Object.values(topics)
  return [
    { topic: 'operations', tenantId, resourceId },
    { topic: 'workspace-inventory', tenantId, resourceId },
    ...providers.map((topic) => ({ topic, tenantId, resourceId })),
  ]
}
