// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { availableComputeProfile, availableStorageProfile } from './resources'

const at = '2026-11-01T09:00:00Z'

export const backupDestination = (id: string, changes = {}) => ({
  id,
  name: id,
  resourceGroupId: 'group-apps',
  isolationScopeId: 'group-apps-default',
  endpoint: 'https://s3.example.com',
  bucket: 'pole-backups',
  prefix: 'tenant-a',
  credentialSecretId: 'secret-s3',
  accessKeyIdKey: 'accessKeyId',
  secretAccessKeyKey: 'secretAccessKey',
  revision: 3,
  gitOps: null,
  ...changes,
})

export const backupPolicy = (id: string, changes = {}) => ({
  id,
  name: id,
  resourceGroupId: 'group-orders',
  resourceType: 'pole/postgresql',
  resourceId: 'pg-orders',
  destinationId: 'dest-s3',
  schedule: '0 3 * * *',
  suspended: false,
  retentionDays: 14,
  revision: 1,
  appliedRevision: 1,
  archiveId: 'archive-orders',
  failureCode: null,
  deleting: false,
  nextScheduledAt: null,
  lastSuccessfulBackupAt: null,
  walArchivingStatus: null,
  gitOps: null,
  ...changes,
})

export const backupOperation = (id: string, changes = {}) => ({
  id,
  resourceGroupId: 'group-orders',
  policyId: 'nightly',
  archiveId: 'archive-orders',
  kind: 'Backup',
  state: 'Running',
  createdAt: at,
  updatedAt: at,
  failureCode: null,
  newResourceId: null,
  backupId: null,
  targetTime: null,
  ...changes,
})

export const backupArchive = (id: string, changes = {}) => ({
  id,
  resourceGroupId: 'group-orders',
  resourceType: 'pole/postgresql',
  resourceId: 'pg-orders',
  resourceName: 'orders',
  destinationId: 'dest-s3',
  serverName: 'orders-1',
  active: false,
  createdAt: at,
  supportsPointInTimeRecovery: true,
  storageGiB: 10,
  deploymentTargetId: 'target-1',
  computeProfile: {
    id: availableComputeProfile.id,
    name: availableComputeProfile.displayName,
    ...availableComputeProfile.resources.requests,
  },
  storageProfile: {
    id: availableStorageProfile.id,
    name: availableStorageProfile.displayName,
    mediaType: availableStorageProfile.mediaType,
    performanceTier: availableStorageProfile.performanceTier,
  },
  ...changes,
})
