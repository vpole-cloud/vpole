// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useMemo, useRef, useState } from 'react'
import { fetchTenants } from '../api'
import { useScopedQuery } from '../data/useScopedQuery'
import { useQuerySession } from '../data/querySession'
import { useRealtime } from '../realtime/context'
import {
  readDefaultTenant,
  readTabTenant,
  storeDefaultTenant,
  storeTabTenant,
  takeReturnedTenant,
} from '../shell/tabTenant'

export function useTenants(apiBaseUrl: string, token?: string, enabled = false, userId = '') {
  const session = useQuerySession()
  const realtime = useRealtime()
  const membership = realtime?.ownsApi(apiBaseUrl) ? realtime : null
  const [tabTenantId, setTabTenantId] = useState(() => {
    takeReturnedTenant(userId)
    return readTabTenant(userId)
  })
  const [defaultTenantId] = useState(readDefaultTenant)
  const query = useScopedQuery({
    scope: [apiBaseUrl, userId],
    key: ['tenants'],
    enabled: enabled && (!membership || Boolean(userId)),
    authorizationScope: 'user',
    interval: 60000,
    realtime: userId ? [{ topic: 'tenant-access', resourceId: userId }] : undefined,
    load: async (signal) => {
      const epoch = membership?.beginMembershipRead(apiBaseUrl, userId)
      const tenants = await fetchTenants(apiBaseUrl, token, signal)
      if (
        signal.aborted ||
        !session.isActive() ||
        (membership &&
          !membership.acceptMembershipSnapshot(
            apiBaseUrl,
            userId,
            epoch!,
            tenants.map((tenant) => tenant.id),
            signal,
          ))
      )
        throw new DOMException('Aborted', 'AbortError')
      return tenants
    },
  })
  const previousCredential = useRef(token)
  const queryIdentity = JSON.stringify(query.queryKey)
  const refresh = query.refresh
  useEffect(() => {
    if (previousCredential.current === token) return
    previousCredential.current = token
    if (!enabled) return
    let active = true
    // Credential rotation revalidates membership without removing usable discovery data.
    void session.client
      .cancelQueries({ queryKey: JSON.parse(queryIdentity), exact: true })
      .then(() => {
        if (active) void refresh()
      })
    return () => {
      active = false
    }
  }, [token, enabled, session, queryIdentity, refresh])
  const items = useMemo(() => query.resource ?? [], [query.resource])
  // A tab that already has a tenant keeps it, even when the user loses access: silently showing
  // another tenant's data would be worse than saying so. The stored default is only a preference.
  const activeTenantId =
    tabTenantId ||
    (
      items.find((tenant) => tenant.id === defaultTenantId) ??
      items.find((tenant) => tenant.isDefault) ??
      items[0]
    )?.id ||
    ''
  if (enabled && query.resource && !tabTenantId && activeTenantId) setTabTenantId(activeTenantId)
  const activeTenant = useMemo(
    () => items.find((tenant) => tenant.id === activeTenantId) ?? null,
    [activeTenantId, items],
  )
  useEffect(() => {
    if (tabTenantId) storeTabTenant(userId, tabTenantId)
  }, [tabTenantId, userId])
  const usableTenantId = activeTenant?.id
  useEffect(() => {
    if (!usableTenantId) return
    // A new tab opens in the tenant of the tab used last, so returning to a tab counts as use.
    const use = () => {
      if (document.visibilityState === 'visible') storeDefaultTenant(usableTenantId)
    }
    use()
    window.addEventListener('focus', use)
    document.addEventListener('visibilitychange', use)
    return () => {
      window.removeEventListener('focus', use)
      document.removeEventListener('visibilitychange', use)
    }
  }, [usableTenantId])
  return {
    items,
    activeTenant,
    activeTenantId,
    status: query.status,
    error: query.error,
    selectTenant: setTabTenantId,
  }
}
