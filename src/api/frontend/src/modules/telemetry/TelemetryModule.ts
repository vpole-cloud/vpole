// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import type { AppModule } from '../../shell/contracts'
import { inAnyGroup } from '../../shell/permissions'
import { TelemetryIcon } from '../../ui/icons'
import { destinationSections, telemetryList, telemetryType } from './pages'
import { telemetryPermissions } from './permissions'
const DestinationListPage = lazy(() =>
  import('./DestinationListPage').then((module) => ({ default: module.DestinationListPage })),
)
const NewDestinationPage = lazy(() =>
  import('./NewDestinationPage').then((module) => ({ default: module.NewDestinationPage })),
)
const DestinationPage = lazy(() =>
  import('./DestinationPage').then((module) => ({ default: module.DestinationPage })),
)

/** Not in `modules/index.ts` yet: it becomes available with the pages of the services (#198). */
export const telemetryModule: AppModule = {
  id: 'telemetry',
  views: [
    {
      id: 'telemetry',
      label: telemetryList,
      path: '/telemetry',
      navigation: { group: 'Delivery', icon: TelemetryIcon },
      component: DestinationListPage,
      pages: {
        new: NewDestinationPage,
        resource: { component: DestinationPage, sections: destinationSections },
      },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: telemetryType, label: 'Telemetry destination', viewId: 'telemetry' }],
  commands: [
    {
      id: 'telemetry.create',
      label: 'Create telemetry destination',
      viewId: 'telemetry',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(telemetryPermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: telemetryType, resourceId: 'create' }),
    },
  ],
}
