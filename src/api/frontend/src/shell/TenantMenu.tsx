// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { useTenants } from '../hooks/useTenants'
import type { Tenant } from '../types'
import { ChevronIcon } from '../ui/icons'
import { Menu } from '../ui/Menu'
import { shellPart } from './introductionSteps'

const describe = (tenant: Tenant) =>
  `${tenant.role ?? 'Selected groups'}${tenant.isDefault ? ' · Default' : ''}`

export function TenantMenu({
  tenants: { items, activeTenant, status, error },
  onSelect,
}: {
  tenants: ReturnType<typeof useTenants>
  onSelect: (tenantId: string) => void
}) {
  const name =
    activeTenant?.name ??
    (items.length
      ? 'Select a tenant'
      : status === 'loading'
        ? 'Loading tenants…'
        : 'No tenants available')
  return (
    <div
      className="tenant-menu"
      data-testid="tenant-menu"
      data-tenant-id={activeTenant?.id}
      {...shellPart('tenant-menu')}
    >
      <Menu
        label={`Tenant: ${name}`}
        disabled={items.length === 0}
        trigger={
          <>
            <span className="tenant-menu__mark" aria-hidden="true">
              {activeTenant?.name.slice(0, 1).toUpperCase() ?? '–'}
            </span>
            <span className="tenant-menu__name">
              {name}
              {activeTenant && <small>{describe(activeTenant)}</small>}
            </span>
            <ChevronIcon />
          </>
        }
        groups={[
          {
            label: 'Switch tenant',
            items: items.map((tenant) => ({
              id: tenant.id,
              label: tenant.name,
              detail: describe(tenant),
              checked: tenant.id === activeTenant?.id,
              onSelect: () => onSelect(tenant.id),
            })),
          },
        ]}
      />
      {status === 'error' && (
        <p className="tenant-menu__error" role="alert">
          {error || 'Tenant list unavailable.'}
        </p>
      )}
    </div>
  )
}
