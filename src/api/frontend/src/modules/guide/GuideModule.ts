// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import { guideViewId } from '../../shell/articles'
import type { AppModule } from '../../shell/contracts'
import { BookIcon } from '../../ui/icons'

const GuidePage = lazy(() =>
  import('./GuidePage').then((module) => ({ default: module.GuidePage })),
)
const ArticlePage = lazy(() =>
  import('./ArticlePage').then((module) => ({ default: module.ArticlePage })),
)

/** Shows the articles that the modules contribute. */
export const guideModule: AppModule = {
  id: 'guide',
  views: [
    {
      id: guideViewId,
      label: 'Guide',
      path: '/guide',
      navigation: { topBar: true, icon: BookIcon },
      component: GuidePage,
      pages: {
        resource: { component: ArticlePage, sections: [{ id: 'article', label: 'Article' }] },
      },
      access: 'authenticated',
    },
  ],
}
