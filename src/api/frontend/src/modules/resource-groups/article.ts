// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GuideArticle } from '../../shell/articles'

export const resourceGroupsArticle: GuideArticle = {
  id: 'resource-groups',
  title: 'Resource groups',
  summary: 'Keep the parts of one application together',
  group: 'Basics',
  viewId: 'resource-groups',
  words: ['isolation scope', 'namespace', 'project', 'environment'],
  load: () => import('./guide/resource-groups.md'),
}
