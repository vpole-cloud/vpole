// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useAppServices } from '../shell/AppContext'
import { accessDenied, type Permission } from '../shell/permissions'
import { EmptyState } from './components'

/**
 * A view of the whole tenant, which a role in selected resource groups does not open. It explains
 * missing access instead of showing the refused reads as failures; the API still authorizes them.
 */
export function TenantAccessGate({
  title,
  permission,
  children,
}: {
  title: string
  permission: Permission
  children: ReactNode
}) {
  const { tenant } = useAppServices()
  if (!accessDenied(tenant, permission)) return children
  return (
    <section className="panel">
      <h1>{title}</h1>
      <EmptyState title={`${title} unavailable`}>
        This view covers the whole tenant. Your access is limited to selected resource groups or
        does not include it.
      </EmptyState>
    </section>
  )
}
