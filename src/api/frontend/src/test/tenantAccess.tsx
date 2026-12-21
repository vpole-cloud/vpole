// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useLayoutEffect, type ComponentProps, type ReactNode } from 'react'
import { scopedQueryKey, useQuerySession } from '../data/querySession'
import { useTenantAccess } from '../hooks/useTenantAccess'
import { AppContext } from '../shell/AppContext'
import { AppShell } from '../shell/AppShell'
import type { AppServices } from '../shell/contracts'
import type { TenantRole } from '../types'
import { rememberTenants } from './tenantAccessFetch'

/**
 * The shell as a test renders it. The API grants each listed tenant's role its built-in
 * permissions through `withTenantAccess`; the role prop itself authorizes nothing.
 */
export function TestAppShell(props: ComponentProps<typeof AppShell>) {
  rememberTenants(props.tenants.items)
  return <AppShell {...props} />
}

/**
 * Services whose `tenant.can` comes from the real access read, as in the shell, for views that
 * tests render without the shell. `onRefetch` receives a function that refetches that read.
 */
export function WithTenantAccess({
  services,
  role,
  onRefetch,
  children,
}: {
  services: AppServices
  role: TenantRole | null
  onRefetch?: (refetch: () => Promise<void>) => void
  children: ReactNode
}) {
  const { baseUrl, token, tenantId = '' } = services.api
  const userId = services.auth.userId
  const access = useTenantAccess(baseUrl, token, true, userId, tenantId, role)
  const session = useQuerySession()
  useLayoutEffect(() => {
    onRefetch?.(async () => {
      await session.client.refetchQueries({
        queryKey: scopedQueryKey(session, [baseUrl, userId], ['tenants', tenantId, 'access']),
      })
    })
  })
  return (
    <AppContext.Provider value={{ ...services, tenant: { ...services.tenant, can: access.can } }}>
      {children}
    </AppContext.Provider>
  )
}
