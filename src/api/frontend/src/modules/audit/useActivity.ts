// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useMemo } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { fetchTenantMembers } from '../tenants/api'
import { tenantMemberPermissions } from '../tenants/permissions'
import type { TenantMember } from '../tenants/types'
import { auditApi } from './api'
import { nobodyKnown, personNames, type People } from './people'
import { auditPermissions } from './permissions'
import type { Words } from './sentences'
import type { AuditPageResult, AuditRecord, PlatformAuditRecord } from './types'

export type ListedRecord = PlatformAuditRecord & Partial<Pick<AuditRecord, 'visibility'>>

/** One page of records. Every key starts with 'audit-records', so a console change can read it again. */
export function useActivityRecords({
  queryKey,
  cursor,
  active = true,
  load,
}: {
  queryKey: readonly unknown[]
  cursor?: string
  active?: boolean
  load: (after: string | undefined, signal: AbortSignal) => Promise<AuditPageResult<ListedRecord>>
}) {
  const { api } = useAppServices()
  return useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['audit-records', ...queryKey, cursor ?? null],
    active,
    // Only the newest page can get new records.
    interval: cursor ? false : 60000,
    load: (signal) => load(cursor, signal),
  })
}

/** Whether the words of a record need the people of the tenant. */
const namesPerson = ({ actor, changes }: PlatformAuditRecord) =>
  actor.kind === 'User' ||
  (actor.kind === 'Automation' && Boolean(actor.requestedBy)) ||
  changes.some(({ field }) => field === 'user')

/**
 * The members of the tenant, for the names in `records`; without `records` always. A failed read leaves the
 * records readable, with whole addresses.
 */
export function useTenantPeople(records?: readonly PlatformAuditRecord[]): People {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  const tenantId = api.tenantId ?? ''
  const members = useScopedQuery<TenantMember[]>({
    scope: [api.baseUrl, tenantId],
    key: ['tenant-members', 'members'],
    enabled:
      Boolean(tenantId) &&
      tenant.can(tenantMemberPermissions.membersRead) &&
      (!records || records.some(namesPerson)),
    // Shared with the page of the members. Names change rarely, so not every overview reads them again.
    freshFor: 300000,
    load: (signal) => fetchTenantMembers(api.baseUrl, tenantId, scope.credential(), signal),
  })
  const { resource, failure } = members
  return useMemo(
    () =>
      resource
        ? { items: resource.map(({ userId, email }) => ({ userId, email })), complete: !failure }
        : nobodyKnown,
    [resource, failure],
  )
}

/** Everybody with a platform record. A failed read leaves the records and the other choices readable. */
export function usePlatformPeople(): People {
  const { api } = useAppServices()
  const scope = useApiScope(api)
  const { resource, failure } = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['audit-records', 'platform-people'],
    load: (signal) => auditApi(api.baseUrl, scope.credential).people(signal),
  })
  return useMemo(
    () =>
      resource
        ? {
            // Without an address nothing tells two people apart, so they are no choice of the filter.
            items: resource.items.flatMap(({ userId, email }) =>
              email ? [{ userId, email }] : [],
            ),
            // Without every address a short name could mean two people.
            complete:
              !failure && !resource.isTruncated && resource.items.every(({ email }) => email),
          }
        : nobodyKnown,
    [resource, failure],
  )
}

/** The records of one resource, and whether the reader may see administrator records. */
export function useResourceRecords({
  resourceType,
  resourceId,
  ...rest
}: {
  resourceType: string
  resourceId: string
  cursor?: string
  active?: boolean
  size?: string
}) {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  const client = auditApi(api.baseUrl, scope.credential, api.tenantId)
  // Administrator records and request context change what a read returns, so they partition the cache.
  const administratorRecords = tenant.can(auditPermissions.administratorRecordsRead)
  const { size, cursor, active } = rest
  return useActivityRecords({
    queryKey: ['resource', resourceType, resourceId, administratorRecords, ...(size ? [size] : [])],
    cursor,
    active,
    load: (after, signal) => client.resource(resourceType, resourceId, after, signal, size),
  })
}

/** What the sentences of these records need. */
export function useWords(
  people: People,
  records: readonly PlatformAuditRecord[],
  own?: Words['own'],
): Words {
  const { resourceTypes } = useAppServices()
  return { resourceTypes, own, ...personNames(people, records) }
}
