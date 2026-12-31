// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { availableStorageProfile, placement } from './resources'

export const seaweedFSInstance = (
  id: string,
  group: { id: string; defaultIsolationScopeId: string },
  changes: Record<string, unknown> = {},
) => ({
  id,
  name: id,
  resourceGroupId: group.id,
  spec: {
    mode: 'SingleNode',
    storage: { sizeGb: 10, storageProfileId: 'standard' },
    existingPostgresId: null as string | null,
  },
  tags: [] as string[],
  placement: placement(id, group, {
    endpoints: [
      {
        kind: 's3',
        host: `${id}-s3.${'customer-data-group.'.repeat(3)}svc.cluster.local`,
        port: 8333,
        scheme: 'http',
      },
    ],
  }) as ReturnType<typeof placement> | null,
  revision: 1,
  lifecycle: 'Active',
  deletionRequestedAtUtc: null as string | null,
  deletionDeadlineUtc: null as string | null,
  gitOps: null as Record<string, unknown> | null,
  ...changes,
})
export type SeaweedFSInstance = ReturnType<typeof seaweedFSInstance>

export const seaweedFSBucket = (
  owner: SeaweedFSInstance,
  id: string,
  changes: Record<string, unknown> = {},
) => ({
  id,
  seaweedFSId: owner.id,
  name: id,
  secretId: `${id}-secret`,
  revision: 1,
  lifecycle: 'Active',
  deletionRequestedAtUtc: null as string | null,
  deletionDeadlineUtc: null as string | null,
  ...changes,
})
export type SeaweedFSBucket = ReturnType<typeof seaweedFSBucket>

export const s3Endpoint = {
  id: 's3',
  displayName: 'S3 endpoint',
  protocol: 's3',
  transport: 'TCP',
  port: 8333,
  configuration: [
    {
      key: 'host',
      displayName: 'Host',
      value: 'gateway.' + 'customer-data-group.'.repeat(3) + 'svc',
    },
  ],
}

/** A storage profile that SeaweedFS may use, as it is offered to a tenant. */
export const seaweedFSStorageProfile = {
  ...availableStorageProfile,
  allowedResourceTypes: [...availableStorageProfile.allowedResourceTypes, 'pole/seaweedfs'],
}
