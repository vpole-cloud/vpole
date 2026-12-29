// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { BucketIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { lazy } from 'react'
import { inAnyGroup } from '../../shell/permissions'
import { seaweedFSSections } from './pages'
import { telemetryForm } from '../telemetry/pages'
import { seaweedFSPermissions } from './permissions'
const SeaweedFSListPage = lazy(() =>
  import('./SeaweedFSListPage').then((module) => ({ default: module.SeaweedFSListPage })),
)
const NewSeaweedFSPage = lazy(() =>
  import('./NewSeaweedFSPage').then((module) => ({ default: module.NewSeaweedFSPage })),
)
const SeaweedFSPage = lazy(() =>
  import('./SeaweedFSPage').then((module) => ({ default: module.SeaweedFSPage })),
)

export const seaweedFSModule: AppModule = {
  id: 'seaweedfs',
  views: [
    {
      id: 'seaweedfs',
      label: 'SeaweedFS',
      path: '/seaweedfs',
      navigation: { group: 'Data', icon: BucketIcon },
      component: SeaweedFSListPage,
      pages: {
        new: NewSeaweedFSPage,
        resource: { component: SeaweedFSPage, sections: [...seaweedFSSections, telemetryForm] },
      },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: 'pole/seaweedfs', label: 'SeaweedFS', viewId: 'seaweedfs' }],
  commands: [
    {
      id: 'seaweedfs.create',
      label: 'Create SeaweedFS instance',
      viewId: 'seaweedfs',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(seaweedFSPermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: 'pole/seaweedfs', resourceId: 'create' }),
    },
  ],
}
