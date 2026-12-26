// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import { BranchIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { accessDenied } from '../../shell/permissions'
import { sourceSections } from './pages'
import { gitOpsPermissions } from './permissions'
const SourceListPage = lazy(() =>
  import('./SourceListPage').then((module) => ({ default: module.SourceListPage })),
)
const NewSourcePage = lazy(() =>
  import('./NewSourcePage').then((module) => ({ default: module.NewSourcePage })),
)
const SourcePage = lazy(() =>
  import('./SourcePage').then((module) => ({ default: module.SourcePage })),
)
export const gitOpsModule: AppModule = {
  id: 'gitops',
  views: [
    {
      id: 'gitops',
      label: 'GitOps',
      path: '/gitops',
      navigation: { group: 'Delivery', icon: BranchIcon },
      component: SourceListPage,
      pages: {
        new: NewSourcePage,
        resource: { component: SourcePage, sections: sourceSections },
      },
      access: 'tenant',
      available: ({ tenant }) => !accessDenied(tenant, gitOpsPermissions.read),
    },
  ],
  resourceTypes: [{ id: gitOpsSourceResourceType, label: 'GitOps source', viewId: 'gitops' }],
  commands: [
    {
      id: 'gitops.create',
      label: 'Create GitOps source',
      viewId: 'gitops',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(gitOpsPermissions.manage),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: gitOpsSourceResourceType, resourceId: 'create' }),
    },
  ],
}
