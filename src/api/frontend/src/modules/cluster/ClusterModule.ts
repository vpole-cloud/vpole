// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import type { AppModule } from '../../shell/contracts'
import { LayersIcon } from '../../ui/icons'
import { networkIsolationArticle } from './article'
import { addressesView, clusterView, connectView, credentialsView, isolationView } from './pages'

const ClusterPage = lazy(() =>
  import('./ClusterPage').then((module) => ({ default: module.ClusterPage })),
)
const ConnectPage = lazy(() =>
  import('./ConnectionPages').then((module) => ({ default: module.ConnectPage })),
)
const CredentialsPage = lazy(() =>
  import('./ConnectionPages').then((module) => ({ default: module.CredentialsPage })),
)
const IsolationPage = lazy(() =>
  import('./IsolationPage').then((module) => ({ default: module.IsolationPage })),
)
const AddressesPage = lazy(() =>
  import('./AddressesPage').then((module) => ({ default: module.AddressesPage })),
)
const within = { within: clusterView }

export const clusterModule: AppModule = {
  id: clusterView,
  articles: [networkIsolationArticle],
  views: [
    {
      id: clusterView,
      label: 'Cluster',
      path: '/admin/cluster',
      navigation: { group: 'Infrastructure', icon: LayersIcon },
      component: ClusterPage,
      access: 'platform',
    },
    {
      id: connectView,
      label: 'Connect the cluster',
      path: '/admin/cluster/connect',
      navigation: within,
      component: ConnectPage,
      access: 'platform',
    },
    {
      id: credentialsView,
      label: 'Replace credentials',
      path: '/admin/cluster/credentials',
      navigation: within,
      component: CredentialsPage,
      access: 'platform',
    },
    {
      id: isolationView,
      label: 'Network isolation',
      path: '/admin/cluster/network-isolation',
      navigation: within,
      component: IsolationPage,
      access: 'platform',
    },
    {
      id: addressesView,
      label: 'Public addresses',
      path: '/admin/cluster/public-addresses',
      navigation: within,
      component: AddressesPage,
      access: 'platform',
    },
  ],
}
