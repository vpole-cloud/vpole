// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { DatabaseIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { lazy } from 'react'
import { inAnyGroup } from '../../shell/permissions'
import { postgresPermissions } from './permissions'
import { postgresSections } from './pages'
import { telemetryForm } from '../telemetry/pages'
const PostgresListPage = lazy(() =>
  import('./PostgresListPage').then((module) => ({ default: module.PostgresListPage })),
)
const NewPostgresPage = lazy(() =>
  import('./NewPostgresPage').then((module) => ({ default: module.NewPostgresPage })),
)
const PostgresPage = lazy(() =>
  import('./PostgresPage').then((module) => ({ default: module.PostgresPage })),
)

export const postgresModule: AppModule = {
  id: 'postgres',
  views: [
    {
      id: 'postgres',
      label: 'PostgreSQL',
      path: '/postgres',
      navigation: { group: 'Data', icon: DatabaseIcon },
      component: PostgresListPage,
      pages: {
        new: NewPostgresPage,
        resource: { component: PostgresPage, sections: [...postgresSections, telemetryForm] },
      },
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
