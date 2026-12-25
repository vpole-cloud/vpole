// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { KeyIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { lazy } from 'react'
import { secretSections, secretType } from './pages'
import { inAnyGroup } from '../../shell/permissions'
import { secretPermissions } from './permissions'
const SecretListPage = lazy(() =>
  import('./SecretListPage').then((module) => ({ default: module.SecretListPage })),
)
const NewSecretPage = lazy(() =>
  import('./NewSecretPage').then((module) => ({ default: module.NewSecretPage })),
)
const SecretPage = lazy(() =>
  import('./SecretPage').then((module) => ({ default: module.SecretPage })),
)

export const secretModule: AppModule = {
  id: 'secrets',
  views: [
    {
      id: 'secrets',
      label: 'Secrets',
      path: '/secrets',
      navigation: { group: 'Applications', icon: KeyIcon },
      component: SecretListPage,
      pages: {
        new: NewSecretPage,
        resource: { component: SecretPage, sections: secretSections },
      },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: secretType, label: 'Secret', viewId: 'secrets' }],
  commands: [
    {
      id: 'secrets.create',
      label: 'Create secret',
      viewId: 'secrets',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(secretPermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: secretType, resourceId: 'create' }),
    },
  ],
}
