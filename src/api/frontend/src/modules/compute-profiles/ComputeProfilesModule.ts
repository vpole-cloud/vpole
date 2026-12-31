// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import type { AppModule } from '../../shell/contracts'
import { ApplicationIcon } from '../../ui/icons'
import { computeProfiles, computeProfileSections } from './pages'

const ComputeProfileListPage = lazy(() =>
  import('./ComputeProfileListPage').then((module) => ({ default: module.ComputeProfileListPage })),
)
const NewComputeProfilePage = lazy(() =>
  import('./NewComputeProfilePage').then((module) => ({ default: module.NewComputeProfilePage })),
)
const ComputeProfilePage = lazy(() =>
  import('./ComputeProfilePage').then((module) => ({ default: module.ComputeProfilePage })),
)

export const computeProfilesModule: AppModule = {
  id: computeProfiles,
  views: [
    {
      id: computeProfiles,
      label: 'Compute profiles',
      path: '/admin/compute-profiles',
      navigation: { group: 'Infrastructure', icon: ApplicationIcon },
      component: ComputeProfileListPage,
      pages: {
        new: NewComputeProfilePage,
        resource: { component: ComputeProfilePage, sections: computeProfileSections },
      },
      access: 'platform',
    },
  ],
}
