// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { KeyIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { lazy } from 'react'
import { secretType } from './workspaceState'
import { inAnyGroup } from '../../shell/permissions'
import { secretPermissions } from './permissions'
const SecretsView = lazy(() =>
  import('./SecretsView').then((module) => ({ default: module.SecretsView })),
)

export const secretModule: AppModule = {
  id: 'secrets',
  views: [
    {
      id: 'secrets',
      label: 'Secrets',
      path: '/secrets',
      navigation: { group: 'Applications', icon: KeyIcon },
      component: SecretsView,
      workspace: { defaultSection: 'overview' },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: secretType, label: 'Secret', viewId: 'secrets' }],
  commands: [
    {
      id: 'secrets.create',
      label: 'Create Secret',
      viewId: 'secrets',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(secretPermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: secretType, resourceId: 'create' }),
    },
  ],
}
