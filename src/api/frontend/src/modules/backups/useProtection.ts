// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useMemo } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import type { ListRead } from '../../ui/listState'
import { backupApi, fetchBackupClusterChoices } from './api'
import { protectedDatabases } from './protection'
import type { BackupArchive } from './types'

type Read = ListRead & { resource: unknown }

/** Several reads that a list needs together: it has rows only when all of them answered. */
const together = (...reads: Read[]): ListRead => ({
  resource: reads.every((read) => read.resource !== null) || null,
  isCurrent: reads.every((read) => read.isCurrent),
  isUnconfirmed: reads.some((read) => read.isUnconfirmed),
  status: reads.some((read) => read.status === 'error')
    ? 'error'
    : reads.every((read) => read.status === 'success')
      ? 'success'
      : 'loading',
  failure: reads.find((read) => read.failure)?.failure ?? '',
  refresh: () => Promise.all(reads.map((read) => read.refresh())),
})

/** The requests of the module in the scope of the signed-in user and the active tenant. */
export function useBackupClient() {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  return {
    api,
    origin,
    scope: [api.baseUrl, api.tenantId] as const,
    client: backupApi(api.baseUrl, origin.credential, api.tenantId),
  }
}

export function useDestinations() {
  const { client, scope } = useBackupClient()
  return useScopedQuery({
    scope,
    key: ['backups', 'destinations'],
    interval: 60000,
    load: client.destinations,
  })
}

/** Every database of the tenant with its policy and copies, newest operations included. */
export function useProtection() {
  const { api, origin, client, scope } = useBackupClient()
  const policies = useScopedQuery({
    scope,
    key: ['backups', 'policies'],
    interval: 30000,
    load: client.policies,
  })
  const archives = useScopedQuery({
    scope,
    key: ['backups', 'archives'],
    interval: 60000,
    load: client.archives,
  })
  const operations = useScopedQuery({
    scope,
    key: ['backups', 'operations', 'newest'],
    interval: 10000,
    load: (signal) => client.operations(signal),
  })
  const clusters = useScopedQuery({
    scope,
    key: ['backups', 'cluster-choices'],
    interval: 60000,
    load: (signal) =>
      fetchBackupClusterChoices(api.baseUrl, origin.credential, api.tenantId, signal),
  })
  const databases = useMemo(
    () =>
      policies.resource && archives.resource
        ? protectedDatabases({
            policies: policies.resource,
            archives: archives.resource,
            clusters: clusters.resource,
            operations: operations.resource?.items ?? [],
          })
        : null,
    [policies.resource, archives.resource, clusters.resource, operations.resource],
  )
  return {
    databases,
    read: together(policies, archives),
    clusters,
    operations,
  }
}

/**
 * The completed copies of one archive, newest first. Every read asks the storage itself, so there is no
 * regular one.
 */
export function useCopies(archive: BackupArchive | undefined) {
  const { client, scope } = useBackupClient()
  const catalog = useScopedQuery({
    scope,
    key: ['backups', 'catalog', archive?.id ?? ''],
    enabled: Boolean(archive),
    load: (signal) => client.catalog(archive!.id, signal),
  })
  const copies =
    catalog.resource &&
    [...catalog.resource].sort((a, b) => Date.parse(b.completedAt) - Date.parse(a.completedAt))
  return { catalog, copies }
}
