// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { LayersIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { lazy } from 'react'
import { inAnyGroup } from '../../shell/permissions'
import { redisSections } from './pages'
import { telemetryForm } from '../telemetry/pages'
import { redisPermissions } from './permissions'
const RedisListPage = lazy(() =>
  import('./RedisListPage').then((module) => ({ default: module.RedisListPage })),
)
const NewRedisPage = lazy(() =>
  import('./NewRedisPage').then((module) => ({ default: module.NewRedisPage })),
)
const RedisPage = lazy(() =>
  import('./RedisPage').then((module) => ({ default: module.RedisPage })),
)

export const redisModule: AppModule = {
  id: 'redis',
  views: [
    {
      id: 'redis',
      label: 'Redis',
      path: '/redis',
      navigation: { group: 'Data', icon: LayersIcon },
      component: RedisListPage,
      pages: {
        new: NewRedisPage,
        resource: { component: RedisPage, sections: [...redisSections, telemetryForm] },
      },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: 'pole/redis', label: 'Redis', viewId: 'redis' }],
  commands: [
    {
      id: 'redis.create',
      label: 'Create Redis service',
      viewId: 'redis',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(redisPermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: 'pole/redis', resourceId: 'create' }),
    },
  ],
}
