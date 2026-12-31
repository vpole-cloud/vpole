// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ComponentType } from 'react'
import type { Tenant } from '../types'
import type { GuideArticle } from './articles'
import type { Permission, PermissionContext } from './permissions'
import type { PageRoute } from './routes'

export type Theme = 'light' | 'dark'
export interface ResourceIdentity {
  resourceTypeId: string
  resourceId: string
  section?: string
  /** One entry of the section, such as a run. */
  item?: string
  fragment?: string
  /** The resource group that a creation page starts with. */
  group?: string
  /** What else the page starts with. */
  query?: Record<string, string>
}

export interface AppServices {
  /** The signed-in user; the shell renders only while there is a session. */
  auth: {
    userId: string
    userName?: string
    email?: string
    isPlatformAdmin: boolean
    logout: () => void
  }
  tenant: {
    active: Tenant | null
    /** The API answered that the user belongs to no tenant. */
    none?: boolean
    /**
     * Whether the signed-in user's effective access in the active tenant grants a permission,
     * optionally within a resource group. False while access is loading, missing, failed or
     * stale. It only shapes the console; the API authorizes every request.
     */
    can: (permission: Permission, context?: PermissionContext) => boolean
    /** True until the API answers what the user may do here; `can` grants nothing meanwhile. */
    accessUnknown?: boolean
    /** The user's other tenants. */
    others: readonly Tenant[]
    /** Shows the current page in another of the user's tenants; the tenant menu opens its list. */
    openPageIn: (tenantId: string) => void
  }
  api: { baseUrl: string; token?: string; tenantId?: string }
  navigation: {
    viewId: string
    /** The page that the URL names. */
    route: PageRoute
    /** The page was opened again with the link back from the administration area. */
    returned?: boolean
    /** The query of the current page, such as filters and a page number. */
    search: string
    setSearch: (params: URLSearchParams, options?: { replace?: boolean }) => void
    /** Opens a view or an entry of it. `replace` means the same as for `openResource`. */
    goTo: (viewId: string, resourceId?: string, options?: { replace?: boolean }) => void
    /** The address of a view, or of its resource. A plain `<a href>` with it stays in the console. */
    href: (viewId: string, resourceId?: string, section?: string, item?: string) => string
    /**
     * Opens a resource. `replace` follows an accepted save: the current page's draft is not asked
     * about, and Back does not return to the page.
     */
    openResource: (resource: ResourceIdentity, options?: { replace?: boolean }) => void
    resourceHref: (resource: ResourceIdentity) => string
    registerUnsavedChanges: (label: string) => () => void
  }
  theme: { value: Theme; set: (theme: Theme) => void }
  notifications: { publish: (message: string, tone?: 'info' | 'error') => void }
  resourceTypes: readonly ResourceTypeRegistration[]
  views: readonly AppView[]
  articles: readonly GuideArticle[]
}

/** The groups of a tenant's menu, in order. `General` comes first and has no heading. */
export const navigationGroups = ['General', 'Applications', 'Data', 'Delivery', 'Tenant'] as const
/** The groups of the menu of the administration area, in order. */
export const administrationGroups = ['Infrastructure', 'People', 'History'] as const
export type NavigationGroup =
  (typeof navigationGroups)[number] | (typeof administrationGroups)[number]

export interface ResourcePages {
  /** Left out when the console cannot create an entry, such as an article. */
  new?: ComponentType
  /** One page for all sections, so drafts survive switching between them. */
  resource: {
    component: ComponentType<{ id: string; section: string; item?: string }>
    /**
     * The first section opens without a section in the address. A section with `items` also has a page for
     * each of its entries, at `<id>/<section>/<item>`.
     */
    sections: readonly { id: string; label: string; items?: boolean }[]
    /**
     * Where a section of an earlier address is now. The console opens the new place and replaces the
     * address, so Back does not return to the old one.
     */
    moved?: (section: string, fragment: string) => { section: string; item?: string } | undefined
  }
}

export interface AppView {
  id: string
  label: string
  /** The address of the view, such as `/postgres`. It is unique and not reserved; see `routes.ts`. */
  path: string
  /**
   * Its place in the navigation, with an icon of `ui/icons.tsx`. A view `within` another one has no entry
   * of its own: the pages of that view link to it, and the menu marks the entry of that view. A view in
   * the `topBar` stands beside the user on every page, because it belongs to no tenant.
   */
  navigation:
    | { group: NavigationGroup; icon: ComponentType }
    | { topBar: true; icon: ComponentType }
    | { within: string }
  /** The view itself, or the list when the view has `pages`. */
  component: ComponentType
  /** The creation and resource pages below `path`: `new`, `<id>` and `<id>/<section>`. */
  pages?: ResourcePages
  /**
   * A `platform` view belongs to the administration area: its address starts with `/admin/`, it stands in
   * the menu of the area, and the shell shows it only to a platform administrator, with or without a tenant.
   */
  access: 'authenticated' | 'tenant' | 'platform'
  /** Hides a view from navigation when the reader cannot use it; the view and server still check access. */
  available?: (context: Pick<AppServices, 'auth' | 'tenant'>) => boolean
}

export interface ResourceTypeRegistration {
  id: string
  label: string
  viewId: string
}

export interface AppCommand {
  id: string
  label: string
  viewId: string
  surface?: 'palette' | 'both'
  available?: (
    context: Pick<AppServices, 'auth' | 'tenant' | 'resourceTypes'> & {
      location: Pick<AppServices['navigation'], 'viewId' | 'route' | 'search'>
    },
  ) => boolean
  run: (services: AppServices) => void
}

export interface AppModule {
  id: string
  views: readonly AppView[]
  resourceTypes?: readonly ResourceTypeRegistration[]
  commands?: readonly AppCommand[]
  articles?: readonly GuideArticle[]
}

export interface AppRegistry {
  views: readonly AppView[]
  resourceTypes: readonly ResourceTypeRegistration[]
  commands: readonly AppCommand[]
  articles: readonly GuideArticle[]
}
