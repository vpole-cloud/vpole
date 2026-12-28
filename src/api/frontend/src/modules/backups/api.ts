// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson, sendWithoutResponse } from '../../api/transport'
import { fetchPostgresClusters } from '../postgres/api'
import { fetchIsolationScopes, fetchResourceGroup } from '../resource-groups/api'
import { fetchSecrets } from '../secrets/api'
import type { BackupConfigurationVersion } from './configurationModel'
import type { SecretMetadata } from '../secrets/types'
import type { PostgresCluster } from '../postgres/types'
import type {
  BackupArchive,
  BackupCatalogEntry,
  BackupDestination,
  BackupDestinationInput,
  BackupOperation,
  BackupOperationPage,
  BackupPolicy,
  BackupPolicyChange,
  BackupPolicyInput,
  BackupRestoreInput,
  SavedBackup,
} from './types'

/** Refuses a change of anything but the version that the reader saw. */
const ifUnchanged = (version?: BackupConfigurationVersion): Record<string, string> =>
  version ? { 'If-Match': `"${version.id}.${version.revision}"` } : {}

export function backupApi(
  baseUrl: string,
  credential: () => string | undefined,
  tenantId?: string,
) {
  const url = (path: string) => `${baseUrl}/api/v1/backups/${path}`
  const read = <T>(path: string, signal: AbortSignal) =>
    fetchJson<T>(url(path), { headers: buildHeaders(credential(), tenantId), signal })
  const write = <T>(
    path: string,
    method: string,
    body: unknown,
    signal: AbortSignal,
    version?: BackupConfigurationVersion,
  ) =>
    sendJson<T>(url(path), {
      method,
      headers: { ...buildHeaders(credential(), tenantId), ...ifUnchanged(version) },
      body: JSON.stringify(body),
      signal,
    })
  const remove = (path: string, version: BackupConfigurationVersion, signal: AbortSignal) =>
    sendWithoutResponse(url(`${path}/${encodeURIComponent(version.name)}`), {
      method: 'DELETE',
      headers: { ...buildHeaders(credential(), tenantId), ...ifUnchanged(version) },
      signal,
    })
  return {
    destinations: (signal: AbortSignal) => read<BackupDestination[]>('destinations', signal),
    policies: (signal: AbortSignal) => read<BackupPolicy[]>('policies', signal),
    archives: (signal: AbortSignal) => read<BackupArchive[]>('archives', signal),
    operations: (signal: AbortSignal, after?: string) =>
      read<BackupOperationPage>(
        `operations?pageSize=50${after ? `&after=${encodeURIComponent(after)}` : ''}`,
        signal,
      ),
    forgetArchive: (id: string, signal: AbortSignal) =>
      sendWithoutResponse(url(`archives/${encodeURIComponent(id)}?confirmed=true`), {
        method: 'DELETE',
        headers: buildHeaders(credential(), tenantId),
        signal,
      }),
    catalog: (id: string, signal: AbortSignal) =>
      read<BackupCatalogEntry[]>(`archives/${encodeURIComponent(id)}/backups`, signal),
    createDestination: (body: BackupDestinationInput, signal: AbortSignal) =>
      write<SavedBackup>('destinations', 'POST', body, signal),
    createPolicy: (body: BackupPolicyInput, signal: AbortSignal) =>
      write<SavedBackup>('policies', 'POST', body, signal),
    changePolicy: (
      policy: BackupConfigurationVersion,
      change: BackupPolicyChange,
      signal: AbortSignal,
    ) =>
      write<SavedBackup>(
        `policies/${encodeURIComponent(policy.name)}`,
        'PUT',
        change,
        signal,
        policy,
      ),
    deletePolicy: (policy: BackupConfigurationVersion, signal: AbortSignal) =>
      remove('policies', policy, signal),
    deleteDestination: (destination: BackupConfigurationVersion, signal: AbortSignal) =>
      remove('destinations', destination, signal),
    run: (policyId: string, idempotencyKey: string, signal: AbortSignal) =>
      write<BackupOperation>(
        `policies/${encodeURIComponent(policyId)}/runs`,
        'POST',
        { idempotencyKey },
        signal,
      ),
    restore: (archiveId: string, body: BackupRestoreInput, signal: AbortSignal) =>
      write<BackupOperation>(
        `archives/${encodeURIComponent(archiveId)}/restores`,
        'POST',
        body,
        signal,
      ),
  }
}

export async function fetchBackupCredentialChoices(
  baseUrl: string,
  credential: () => string | undefined,
  tenantId: string | undefined,
  signal: AbortSignal,
) {
  const items: SecretMetadata[] = []
  let cursor: string | undefined
  do {
    const page = await fetchSecrets(baseUrl, cursor, credential(), tenantId, signal)
    items.push(...page.items)
    cursor = page.nextCursor ?? undefined
  } while (cursor)
  return items
}

/** The names of the resource group and the isolation scope of a secret, which has only their IDs. */
export async function fetchSecretPlacement(
  baseUrl: string,
  credential: () => string | undefined,
  tenantId: string | undefined,
  { resourceGroupId, isolationScopeId }: SecretMetadata,
  signal: AbortSignal,
) {
  const [group, scopes] = await Promise.all([
    fetchResourceGroup(baseUrl, resourceGroupId, credential(), tenantId, signal),
    fetchIsolationScopes(baseUrl, resourceGroupId, credential(), tenantId, signal),
  ])
  const scope = scopes.find((item) => item.id === isolationScopeId)
  if (!scope)
    throw new Error('The isolation scope of this secret was not found. Select another secret.')
  return { resourceGroup: group.name, isolationScope: scope.name }
}

export async function fetchBackupClusterChoices(
  baseUrl: string,
  credential: () => string | undefined,
  tenantId: string | undefined,
  signal: AbortSignal,
) {
  const items: PostgresCluster[] = []
  let pageNumber = 1
  let total: number
  do {
    const page = await fetchPostgresClusters(
      baseUrl,
      credential(),
      tenantId,
      signal,
      pageNumber,
      200,
    )
    items.push(...page.items)
    if (page.items.length === 0) break
    total = page.totalCount
    pageNumber++
  } while (items.length < total)
  return items
}
