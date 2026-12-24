// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import { ActivityIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { auditPermissions } from './permissions'

const ActivityView = lazy(() =>
  import('./ActivityView').then((module) => ({ default: module.ActivityView })),
)
const PlatformActivityView = lazy(() =>
  import('./PlatformActivityView').then((module) => ({ default: module.PlatformActivityView })),
)

export const auditModule: AppModule = {
  id: 'audit',
  views: [
    {
      id: 'activity',
      label: 'Activity',
      path: '/activity',
      navigation: { group: 'Tenant', icon: ActivityIcon },
      component: ActivityView,
      access: 'tenant',
      available: ({ tenant }) => tenant.can(auditPermissions.tenantRead),
    },
    {
      id: 'platform-activity',
      label: 'Platform activity',
      path: '/admin/activity',
      navigation: { group: 'Platform', icon: ActivityIcon },
      component: PlatformActivityView,
      access: 'authenticated',
      available: ({ auth }) => auth.isPlatformAdmin,
    },
  ],
}
