// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import type { BackupArchive } from './types'

type Query<T> = Parameters<typeof hasHealthyCurrentQueryData<T[]>>[0]

/** Whether the current data still holds what a dialog asks about; a failed read answers no. */
export const stillHolds = <T>(query: Query<T>, matches: (item: T) => boolean) =>
  hasHealthyCurrentQueryData(query) && query.resource.some(matches)

const identity = (archive: BackupArchive) =>
  JSON.stringify([
    archive.id,
    archive.resourceType,
    archive.resourceId,
    archive.resourceName,
    archive.destinationId,
    archive.serverName,
    archive.active,
    archive.storageGiB,
    archive.supportsPointInTimeRecovery,
    archive.deploymentTargetId,
    archive.computeProfile.id,
    archive.storageProfile.id,
  ])
/** An archive has no revision, so everything that a restore or a removal depends on is compared. */
export const sameArchive = (one: BackupArchive, other: BackupArchive) =>
  identity(one) === identity(other)
