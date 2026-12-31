// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GuideArticle } from '../../shell/articles'
import { clusterView } from './pages'

export const networkIsolationArticle: GuideArticle = {
  id: 'network-isolation',
  title: 'Check network isolation',
  summary: 'Find out whether a cluster keeps tenants apart',
  group: 'Administration',
  viewId: clusterView,
  words: ['network policy', 'NetworkPolicy', 'CNI', 'Kubernetes', 'cluster', 'tenant'],
  load: () => import('./guide/network-isolation.md'),
}
