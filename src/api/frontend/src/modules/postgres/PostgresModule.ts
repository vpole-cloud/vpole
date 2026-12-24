// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppModule } from '../../shell/contracts'
import { lazy } from 'react'
import { inAnyGroup } from '../../shell/permissions'
import { postgresPermissions } from './permissions'
const PostgresView = lazy(() =>
  import('./PostgresView').then((module) => ({ default: module.PostgresView })),
)

export const postgresModule: AppModule = {
  id: 'postgres',
  views: [
    {
      id: 'postgres',
      label: 'PostgreSQL',
      path: '/postgres',
      component: PostgresView,
      workspace: { defaultSection: 'overview' },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: 'pole/postgresql', label: 'PostgreSQL', viewId: 'postgres' }],
  commands: [
    {
      id: 'postgres.create',
      label: 'Create PostgreSQL database',
      viewId: 'postgres',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(postgresPermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: 'pole/postgresql', resourceId: 'create' }),
    },
  ],
}
