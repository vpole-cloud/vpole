// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApplicationIcon } from '../../ui/icons'
import type { AppCommand, AppModule, AppServices } from '../../shell/contracts'
import { lazy } from 'react'
import { inAnyGroup } from '../../shell/permissions'
import { webServicesArticle } from './article'
import { movedSection, webServiceSections, webServiceType } from './pages'
import { telemetryForm } from '../telemetry/pages'
import { webServicePermissions } from './permissions'
const WebServicesListPage = lazy(() =>
  import('./WebServicesListPage').then((module) => ({ default: module.WebServicesListPage })),
)
const NewWebServicePage = lazy(() =>
  import('./NewWebServicePage').then((module) => ({ default: module.NewWebServicePage })),
)
const WebServicePage = lazy(() =>
  import('./WebServicePage').then((module) => ({ default: module.WebServicePage })),
)

type CommandContext = Parameters<NonNullable<AppCommand['available']>>[0]

/** The service whose page is open; a command that needs one is offered only there. */
const openService = ({ route }: Pick<AppServices['navigation'], 'route'>) =>
  route.kind === 'resource' && route.viewId === 'web-services' ? route.resourceId : undefined

export const webServicesModule: AppModule = {
  id: 'web-services',
  articles: [webServicesArticle],
  views: [
    {
      id: 'web-services',
      label: 'Web services',
      path: '/web-services',
      navigation: { group: 'Applications', icon: ApplicationIcon },
      component: WebServicesListPage,
      pages: {
        new: NewWebServicePage,
        resource: {
          component: WebServicePage,
          sections: [...webServiceSections, telemetryForm],
          moved: movedSection,
        },
      },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: 'pole/web-service', label: 'Web service', viewId: 'web-services' }],
  commands: [
    {
      id: 'web-services.create',
      label: 'Create web service',
      viewId: 'web-services',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(webServicePermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: 'pole/web-service', resourceId: 'create' }),
    },
    ...(['deployments', 'logs', 'configuration'] as const).map((section) => ({
      id: `web-services.${section}`,
      label: `Open service ${section}`,
      viewId: 'web-services',
      surface: 'palette' as const,
      available: ({ location }: CommandContext) => Boolean(openService(location)),
      run: ({ navigation }: AppServices) =>
        navigation.openResource({
          resourceTypeId: webServiceType,
          resourceId: openService(navigation)!,
          section,
        }),
    })),
    {
      id: 'web-services.copy-link',
      label: 'Copy service link',
      viewId: 'web-services',
      surface: 'palette',
      available: ({ location }) => Boolean(openService(location)),
      run: ({ navigation, notifications }) => {
        const href = navigation.resourceHref({
          resourceTypeId: webServiceType,
          resourceId: openService(navigation)!,
        })
        if (!navigator.clipboard) {
          notifications.publish(
            'Copy is unavailable in this browser. Use the resource link.',
            'error',
          )
          return
        }
        void navigator.clipboard
          .writeText(new URL(href, window.location.origin).href)
          .then(() => notifications.publish('Service link copied.'))
          .catch(() => notifications.publish('Unable to copy this link.', 'error'))
      },
    },
  ],
}
