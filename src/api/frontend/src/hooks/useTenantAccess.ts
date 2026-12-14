// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState } from 'react'
import { fetchTenantAccess } from '../api'
import { useScopedQuery } from '../data/useScopedQuery'
import { useQuerySession } from '../data/querySession'
import { useRealtime } from '../realtime/context'
import { accessAllows, type Permission, type PermissionContext } from '../shell/permissions'
import type { TenantAccess, TenantRole } from '../types'

/** An authoritative access read, stamped with the user, tenant and membership epoch it answered. */
interface AcceptedAccess {
  userId: string
  tenantId: string
  discoveredRole: TenantRole | null
  epoch?: number
  access: TenantAccess
}

/**
 * The signed-in user's effective permissions in the active tenant. The query lives with tenant
 * discovery (user scope, `tenants` key), so own-subject `tenant-access` hints and access
 * revocations refresh it together with the membership list.
 *
 * `can` grants nothing while access is loading, missing or failed, for another user or tenant, or
 * while the tenant is blocked. A read begun before an access change is never accepted.
 *
 * The role tenant discovery reports only identifies the read: when discovery sees another role,
 * the access read for the previous role stops granting and a new one is fetched. The role never
 * grants a permission itself.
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
  const query = useScopedQuery<AcceptedAccess>({
    scope: [apiBaseUrl, userId],
    key: ['tenants', tenantId, 'access', discoveredRole],
    enabled: enabled && Boolean(userId) && Boolean(tenantId),
    authorizationScope: 'user',
    interval: 60000,
    realtime: userId ? [{ topic: 'tenant-access', resourceId: userId }] : undefined,
    load: async (signal) => {
      const epoch = membership?.beginMembershipRead(apiBaseUrl, userId)
      const access = await fetchTenantAccess(apiBaseUrl, tenantId, token, signal)
      if (
        signal.aborted ||
        !session.isActive() ||
        (membership && !membership.membershipReadCurrent(apiBaseUrl, userId, epoch!))
      )
        throw new DOMException('Aborted', 'AbortError')
      if (access.tenantId !== tenantId)
        throw new Error('The access response belongs to another tenant.')
      return { userId, tenantId, discoveredRole, epoch, access }
    },
  })
  const accepted = query.resource
  const valid =
    accepted !== null &&
    query.status !== 'error' &&
    !query.error &&
    query.isCurrent &&
    accepted.userId === userId &&
    accepted.tenantId === tenantId &&
    accepted.discoveredRole === discoveredRole &&
    (!membership || membership.allowed(apiBaseUrl, tenantId))
  const fresh =
    valid && (!membership || membership.membershipReadCurrent(apiBaseUrl, userId, accepted.epoch!))
  // After an access change this view keeps the read it already relied on until the refresh lands,
  // so actions do not flicker. A read it never accepted, such as cached access of a tenant opened
  // again after the change, stays unusable until a fresh read.
  const [held, setHeld] = useState<AcceptedAccess | null>(null)
  if (fresh && held !== accepted) setHeld(accepted)
  else if (
    held &&
    (held.userId !== userId || held.tenantId !== tenantId || held.discoveredRole !== discoveredRole)
  )
    setHeld(null)
  const access = fresh || (valid && held === accepted) ? accepted.access : null
  const can = useCallback(
    (permission: Permission, context?: PermissionContext) =>
      accessAllows(access, permission, context),
    [access],
  )
  return { access, status: query.status, error: query.error, can }
}
