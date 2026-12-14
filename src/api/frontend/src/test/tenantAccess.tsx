// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ComponentProps } from 'react'
import { AppShell } from '../shell/AppShell'
import { rememberTenants } from './tenantAccessFetch'

/**
 * The shell as a test renders it. The API grants each listed tenant's role its built-in
 * permissions through `withTenantAccess`; the role prop itself authorizes nothing.
 */
export function TestAppShell(props: ComponentProps<typeof AppShell>) {
  rememberTenants(props.tenants.items)
  return <AppShell {...props} />
}
