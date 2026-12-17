// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState } from 'react'
import { ApiError, fetchTenantAccess } from '../api'
import { useScopedQuery } from '../data/useScopedQuery'
import { useQuerySession } from '../data/querySession'
import { useRealtime } from '../realtime/context'
import { accessAllows, type Permission, type PermissionContext } from '../shell/permissions'
import type { TenantAccess, TenantRole } from '../types'

/**
 * An authoritative access answer, stamped with the user, tenant, discovered role and membership
 * epoch it answered. `access` is null when the API refused the read: the membership is gone.
 */
interface AccessRead {
  userId: string
  tenantId: string
  discoveredRole: TenantRole | null
  epoch?: number
  access: TenantAccess | null
}

/** A read overtaken by an access change is repeated at most this many times. */
const fencedRereads = 3

/**
 * The signed-in user's effective permissions in the active tenant. The query lives with tenant
 * discovery (user scope, `tenants` key), so own-subject `tenant-access` hints and access
 * revocations refresh it together with the membership list.
 *
 * `can` grants nothing before this view accepts a current read, for another user, tenant or
 * discovered role, after the API refuses the read, or while the tenant is blocked. A read begun
 * before an access change is repeated rather than accepted.
 *
 * Once accepted, access stays usable while it refreshes and when a refresh fails in transport, so
 * one failed poll does not hide actions or remount the views keyed by them. Only a refusal, a
 * revocation or a change of user, tenant or discovered role drops it. The discovered role only
 * identifies the read and never grants a permission itself.
 */
export function useTenantAccess(
  apiBaseUrl: string,
  token: string | undefined,
  enabled: boolean,
  userId: string,
  tenantId: string,
  discoveredRole: TenantRole | null,
) {
  const session = useQuerySession()
  const realtime = useRealtime()
  const membership = realtime?.ownsApi(apiBaseUrl) ? realtime : null
  const query = useScopedQuery<AccessRead>({
    scope: [apiBaseUrl, userId],
    key: ['tenants', tenantId, 'access', discoveredRole],
    enabled: enabled && Boolean(userId) && Boolean(tenantId),
    authorizationScope: 'user',
    interval: 60000,
    realtime: userId ? [{ topic: 'tenant-access', resourceId: userId }] : undefined,
    load: async (signal) => {
      for (let attempt = 0; ; attempt++) {
        const epoch = membership?.beginMembershipRead(apiBaseUrl, userId)
        let access: TenantAccess | null
        try {
          access = await fetchTenantAccess(apiBaseUrl, tenantId, token, signal)
        } catch (error) {
          // A refusal is an answer: the caller holds no membership, so nothing is granted.
          if (!(error instanceof ApiError) || (error.status !== 401 && error.status !== 403))
            throw error
          access = null
        }
        if (signal.aborted || !session.isActive()) throw new DOMException('Aborted', 'AbortError')
        // An access change during the read makes its answer stale: read again under the new epoch.
        if (membership && !membership.membershipReadCurrent(apiBaseUrl, userId, epoch!)) {
          if (attempt < fencedRereads) continue
          throw new DOMException('Aborted', 'AbortError')
        }
        if (access && access.tenantId !== tenantId) access = null
        return { userId, tenantId, discoveredRole, epoch, access }
      }
    },
  })
  const read = query.resource
  const blocked = Boolean(membership && !membership.allowed(apiBaseUrl, tenantId))
  const sameIdentity = (value: AccessRead) =>
    value.userId === userId &&
    value.tenantId === tenantId &&
    value.discoveredRole === discoveredRole
  const answered = read !== null && query.isCurrent && sameIdentity(read)
  const fresh =
    answered && (!membership || membership.membershipReadCurrent(apiBaseUrl, userId, read.epoch!))
  // The read this view relies on. A fresh answer replaces it. A refusal, a revocation, a disabled
  // query or another identity clears it, so a pre-revocation read never grants after a restore.
  // Loading, a stale-epoch cache entry and a failed refresh keep it.
  const [held, setHeld] = useState<AccessRead | null>(null)
  const keep =
    held !== null &&
    sameIdentity(held) &&
    !blocked &&
    query.status !== 'idle' &&
    !(answered && read.access === null)
  if (!blocked && fresh && read.access && held !== read) setHeld(read)
  else if (held && !keep) setHeld(null)
  const access = !blocked && fresh && read.access ? read.access : keep ? held.access : null
  const can = useCallback(
    (permission: Permission, context?: PermissionContext) =>
      accessAllows(access, permission, context),
    [access],
  )
  // A refusal is an answer; a read that is loading, overtaken or failed is not.
  const unknown = access === null && !(answered && read.access === null)
  return { access, unknown, status: query.status, error: query.error, can }
}
