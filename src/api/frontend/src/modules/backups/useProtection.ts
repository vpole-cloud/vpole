// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import type { ListRead } from '../../ui/listState'
import { backupApi, fetchBackupClusterChoices } from './api'
import { postgresPermissions } from '../postgres/permissions'
import { backupPermissions } from './permissions'
import { protectedDatabases } from './protection'
import type { BackupConfigurationVersion } from './configurationModel'
import type { BackupArchive, BackupDestination, BackupPolicyDraft } from './types'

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

/** Creates and changes policies. A page knows the storage by ID, and a request names it. */
export function usePolicyWrites() {
  const { client } = useBackupClient()
  const destinations = useDestinations()
  const settings = async (
    { destinationId, schedule, retentionDays, suspended }: BackupPolicyDraft,
    signal: AbortSignal,
  ) => {
    const chosen = (items: readonly BackupDestination[] | null) =>
      items?.find((item) => item.id === destinationId)
    const storage = chosen(destinations.resource) ?? chosen(await client.destinations(signal))
    if (!storage) throw new Error('The storage was not found. Select another one.')
    return { destination: storage.name, schedule, retentionDays, suspended }
  }
  return {
    /** Backs up the PostgreSQL database with the given name. */
    create: async (name: string, database: string, draft: BackupPolicyDraft, signal: AbortSignal) =>
      client.createPolicy(
        {
          name,
          service: { kind: 'PostgresCluster', name: database },
          ...(await settings(draft, signal)),
        },
        signal,
      ),
    change: async (
      policy: BackupConfigurationVersion,
      draft: BackupPolicyDraft,
      signal: AbortSignal,
    ) => client.changePolicy(policy, await settings(draft, signal), signal),
  }
}

const answered = (read: { resource: unknown; failure: string }) =>
  read.resource !== null || Boolean(read.failure)

/** Every database of the tenant with its policy, its copies and its one status. */
export function useProtection() {
  const { tenant } = useAppServices()
  const { api, origin, client, scope } = useBackupClient()
  const now = useNow()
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
  // Without policies and archives there is nothing to say. The other two reads only have to end: a status
  // that needs a failed one says that it is not known.
  const databases =
    policies.resource && archives.resource && answered(operations) && answered(clusters)
      ? protectedDatabases({
          policies: policies.resource,
          archives: archives.resource,
          clusters: clusters.resource,
          operations: operations.resource?.items ?? null,
          seesDatabases: (resourceGroupId) =>
            tenant.can(postgresPermissions.read, { resourceGroupId }),
          seesBackups: (resourceGroupId) => tenant.can(backupPermissions.read, { resourceGroupId }),
          now,
        })
      : null
  const needed = [policies, archives]
  const failure =
    needed.find((read) => read.failure)?.failure ||
    // Without a single row, databases that could not be read may still exist.
    (databases?.length === 0 ? clusters.failure : '')
  const read: ListRead = {
    resource: databases,
    isCurrent: needed.every((read) => read.isCurrent),
    isUnconfirmed: [...needed, clusters].some((read) => read.isUnconfirmed),
    status: failure ? 'error' : databases ? 'success' : 'loading',
    failure,
    refresh: () => Promise.all([...needed, clusters].map((read) => read.refresh())),
  }
  return { databases, read, policies, archives, clusters, operations }
}
export type Protection = ReturnType<typeof useProtection>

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
