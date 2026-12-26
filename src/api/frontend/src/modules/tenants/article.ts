// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GuideArticle } from '../../shell/articles'

export const organizationArticle: GuideArticle = {
  id: 'organization',
  title: 'How vPole is organized',
  summary: 'Tenants, resource groups, resources and roles',
  group: 'Basics',
  viewId: 'resource-groups',
  words: ['permissions', 'access', 'Viewer', 'Member', 'Admin', 'Owner', 'quota', 'invitation'],
  load: () => import('./guide/organization.md'),
}
