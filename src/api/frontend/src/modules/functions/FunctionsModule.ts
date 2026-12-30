// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import type { AppModule } from '../../shell/contracts'
import { inAnyGroup } from '../../shell/permissions'
import { FunctionIcon } from '../../ui/icons'
import { functionSections, functionsTitle, functionType } from './pages'
import { functionPermissions } from './permissions'
const FunctionsListPage = lazy(() =>
  import('./FunctionsListPage').then((module) => ({ default: module.FunctionsListPage })),
)
const NewFunctionPage = lazy(() =>
  import('./NewFunctionPage').then((module) => ({ default: module.NewFunctionPage })),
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
      pages: {
        new: NewFunctionPage,
        resource: { component: FunctionPage, sections: functionSections },
      },
      access: 'tenant',
    },
  ],
  resourceTypes: [{ id: functionType, label: 'Function', viewId: 'functions' }],
  commands: [
    {
      id: 'functions.create',
      label: 'Create function',
      viewId: 'functions',
      surface: 'palette',
      available: ({ tenant }) => tenant.can(functionPermissions.write, inAnyGroup),
      run: ({ navigation }) =>
        navigation.openResource({ resourceTypeId: functionType, resourceId: 'create' }),
    },
  ],
}
