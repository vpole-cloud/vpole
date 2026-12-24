// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import type { AppModule } from '../../shell/contracts'
import { accessDenied } from '../../shell/permissions'
import { tenantMemberPermissions } from './permissions'
const MembersView = lazy(() =>
  import('./MembersView').then((module) => ({ default: module.MembersView })),
)
const OwnerRecoveryView = lazy(() =>
  import('./OwnerRecoveryView').then((module) => ({ default: module.OwnerRecoveryView })),
)
export const tenantsModule: AppModule = {
  id: 'tenant-members',
  views: [
    {
      id: 'members',
      label: 'Members',
      path: '/members',
      component: MembersView,
      access: 'tenant',
      available: ({ tenant }) => !accessDenied(tenant, tenantMemberPermissions.membersRead),
    },
    {
      id: 'owner-recovery',
      label: 'Owner recovery',
      path: '/admin/owner-recovery',
      component: OwnerRecoveryView,
      access: 'authenticated',
      available: ({ auth }) => auth.isPlatformAdmin,
    },
  ],
}
