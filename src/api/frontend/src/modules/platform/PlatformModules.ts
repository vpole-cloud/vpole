// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { DiskIcon, FolderIcon, GlobeIcon, OverviewIcon, PlugIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { lazy } from 'react'
import { accessDenied } from '../../shell/permissions'
import { publicAddressesArticle } from '../domains/article'
import { zoneSections } from '../domains/pages'
import { domainPermissions } from '../domains/permissions'
import { resourceGroupsArticle } from '../resource-groups/article'
import { groupSections } from '../resource-groups/pages'
import { telemetryForm } from '../telemetry/pages'
import { resourceGroupPermissions } from '../resource-groups/permissions'
import { gitProviderPermissions } from './permissions'
const OverviewView = lazy(() =>
  import('./PlatformViews').then((module) => ({ default: module.OverviewView })),
)
const IntegrationsView = lazy(() =>
  import('./PlatformViews').then((module) => ({ default: module.IntegrationsView })),
)
const ConnectGitHubPage = lazy(() =>
  import('./ConnectGitHubPage').then((module) => ({ default: module.ConnectGitHubPage })),
)
const StorageView = lazy(() =>
  import('./PlatformViews').then((module) => ({ default: module.StorageView })),
)
const ZoneListPage = lazy(() =>
  import('../domains/ZoneListPage').then((module) => ({ default: module.ZoneListPage })),
)
const NewZonePage = lazy(() =>
  import('../domains/NewZonePage').then((module) => ({ default: module.NewZonePage })),
)
const ZonePage = lazy(() =>
  import('../domains/ZonePage').then((module) => ({ default: module.ZonePage })),
)
const GroupListPage = lazy(() =>
  import('../resource-groups/GroupListPage').then((module) => ({ default: module.GroupListPage })),
)
const NewGroupPage = lazy(() =>
  import('../resource-groups/NewGroupPage').then((module) => ({ default: module.NewGroupPage })),
)
const GroupPage = lazy(() =>
  import('../resource-groups/GroupPage').then((module) => ({ default: module.GroupPage })),
)

export const overviewModule: AppModule = {
  id: 'overview',
  views: [
    {
      id: 'overview',
      label: 'Overview',
      path: '/',
      navigation: { group: 'General', icon: OverviewIcon },
      component: OverviewView,
      access: 'tenant',
    },
  ],
}
export const resourceGroupsModule: AppModule = {
  id: 'resource-groups',
  views: [
    {
      id: 'resource-groups',
      label: 'Resource groups',
      path: '/resource-groups',
      navigation: { group: 'General', icon: FolderIcon },
      component: GroupListPage,
      pages: {
        new: NewGroupPage,
        resource: { component: GroupPage, sections: [...groupSections, telemetryForm] },
      },
      access: 'tenant',
    },
  ],
  articles: [resourceGroupsArticle],
  resourceTypes: [
    { id: 'pole/resource-group', label: 'Resource group', viewId: 'resource-groups' },
  ],
  commands: [
    {
      id: 'resource-groups.create',
      label: 'Create resource group',
      viewId: 'resource-groups',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(resourceGroupPermissions.write),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: 'pole/resource-group', resourceId: 'create' }),
    },
  ],
}
export const domainsModule: AppModule = {
  id: 'domains',
  articles: [publicAddressesArticle],
  views: [
    {
      id: 'domains',
      label: 'Domains',
      path: '/domains',
      navigation: { group: 'Applications', icon: GlobeIcon },
      component: ZoneListPage,
      pages: { new: NewZonePage, resource: { component: ZonePage, sections: zoneSections } },
      access: 'tenant',
      available: ({ tenant }) => !accessDenied(tenant, domainPermissions.read),
    },
  ],
}
export const integrationsModule: AppModule = {
  id: 'integrations',
  views: [
    {
      id: 'integrations',
      label: 'Integrations',
      path: '/integrations',
      navigation: { group: 'Delivery', icon: PlugIcon },
      component: IntegrationsView,
      access: 'tenant',
      available: ({ tenant }) => !accessDenied(tenant, gitProviderPermissions.read),
    },
    {
      id: 'connect-github',
      label: 'Connect a GitHub account',
      path: '/integrations/connect',
      navigation: { within: 'integrations' },
      component: ConnectGitHubPage,
      access: 'tenant',
      available: ({ tenant }) => !accessDenied(tenant, gitProviderPermissions.read),
    },
  ],
}
export const storageModule: AppModule = {
  id: 'storage',
  views: [
    {
      id: 'storage',
      label: 'Storage',
      path: '/admin/storage',
      navigation: { group: 'Platform', icon: DiskIcon },
      component: StorageView,
      access: 'authenticated',
      available: ({ auth }) => auth.isPlatformAdmin,
    },
  ],
}
