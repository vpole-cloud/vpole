// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import type { AppModule } from '../../shell/contracts'
import { canReadTenantActivity } from './access'

const ActivityView = lazy(() =>
  import('./ActivityView').then((module) => ({ default: module.ActivityView })),
)

export const auditModule: AppModule = {
  id: 'audit',
  views: [
    {
      id: 'activity',
      label: 'Activity',
      component: ActivityView,
      access: 'tenant',
      available: ({ tenant }) => canReadTenantActivity(tenant.active?.role),
    },
  ],
}
