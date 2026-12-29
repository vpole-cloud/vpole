// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import type { AppModule } from '../../shell/contracts'
import { FunctionIcon } from '../../ui/icons'
import { functionSections, functionsTitle, functionType } from './pages'
const FunctionsListPage = lazy(() =>
  import('./FunctionsListPage').then((module) => ({ default: module.FunctionsListPage })),
)
const FunctionPage = lazy(() =>
  import('./FunctionPage').then((module) => ({ default: module.FunctionPage })),
)

export const functionsModule: AppModule = {
  id: 'functions',
  views: [
    {
      id: 'functions',
      label: functionsTitle,
      path: '/functions',
      navigation: { group: 'Applications', icon: FunctionIcon },
      component: FunctionsListPage,
      pages: { resource: { component: FunctionPage, sections: functionSections } },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: functionType, label: 'Function', viewId: 'functions' }],
}
