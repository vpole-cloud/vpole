// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppServices } from '../../shell/contracts'
import { canFor } from '../../test/permissionCatalog'
export function gitOpsTestServices(overrides: Partial<AppServices> = {}): AppServices {
  return {
    auth: {
      userId: 'user',
      userName: 'User',
      isPlatformAdmin: false,
      logout: () => {},
    },
    api: { baseUrl: 'https://api.test', tenantId: 'tenant', token: 'token' },
    tenant: {
      active: { id: 'tenant', name: 'Tenant', role: 'Owner', isDefault: true },
      can: canFor('Owner'),
      others: [],
      openPageIn: () => {},
    },
    navigation: {
      viewId: 'gitops',
      route: { kind: 'resource', viewId: 'gitops', resourceId: 'source' },
      search: '?resource=source&section=overview',
      setSearch: () => {},
      href: (viewId, resourceId) => `/${viewId}${resourceId ? `/${resourceId}` : ''}`,
      goTo: () => {},
      openResource: () => {},
      resourceHref: (value) => `/gitops/${value.resourceId}`,
      registerUnsavedChanges: () => () => {},
    },
    theme: { value: 'light', set: () => {} },
    notifications: { publish: () => {} },
    resourceTypes: [],
    views: [],
    articles: [],
    ...overrides,
  }
}
