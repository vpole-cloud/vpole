// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import { BranchIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { accessDenied } from '../../shell/permissions'
import { gitOpsPermissions } from './permissions'
const GitOpsView = lazy(() =>
  import('./GitOpsView').then((module) => ({ default: module.GitOpsView })),
)
export const gitOpsModule: AppModule = {
  id: 'gitops',
  views: [
    {
      id: 'gitops',
      label: 'GitOps',
      path: '/gitops',
      navigation: { group: 'Delivery', icon: BranchIcon },
      component: GitOpsView,
      workspace: { defaultSection: 'overview' },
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
