// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { SessionQueries } from '../data/SessionQueries'
import { sessionIdentity, useQuerySession } from '../data/querySession'
import {
  Suspense,
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type MouseEvent,
} from 'react'
import { TopBandPlaceholder } from '../components/TopBandPlaceholder'
import type { useTenants } from '../hooks/useTenants'
import { useTenantAccess } from '../hooks/useTenantAccess'
import { AppContext } from './AppContext'
import { Button, ConfirmationDialog, EmptyState, Notice } from '../ui/components'
import type { AppRegistry, AppServices, AppView, Theme } from './contracts'
import type { PageRoute } from './routes'
import { SearchPalette } from './SearchPalette'
import { ModuleViewBoundary } from './ModuleViewBoundary'
import { clickedConsoleHref, useConsoleNavigation } from './useConsoleNavigation'

interface AppShellProps {
  registry: AppRegistry
  auth: AppServices['auth']
  api: AppServices['api']
  tenants: ReturnType<typeof useTenants>
}

function initialTheme(): Theme {
  let stored: string | null = null
  try {
    stored = localStorage.getItem('pole.console.theme')
  } catch {
    /* Use the system preference when storage is disabled. */
  }
  if (stored === 'light' || stored === 'dark') return stored
  return window.matchMedia?.('(prefers-color-scheme: dark)').matches ? 'dark' : 'light'
}

export function AppShell(props: AppShellProps) {
  const identity = sessionIdentity(props.api.baseUrl, props.auth.userId)
  return (
    <SessionQueries identity={identity}>
      <AppShellContent {...props} />
    </SessionQueries>
  )
}

function AppShellContent({ registry, auth, api, tenants }: AppShellProps) {
  const session = useQuerySession()
  const [theme, setTheme] = useState(initialTheme)
  const [searchOpen, setSearchOpen] = useState(false)
  const [notification, setNotification] = useState<{
    message: string
    tone: 'info' | 'error'
    scopeKey: string
  } | null>(null)
  const { activeTenant } = tenants
  const access = useTenantAccess(
    api.baseUrl,
    api.token,
    true,
    auth.userId,
    activeTenant?.id ?? '',
    activeTenant?.role ?? null,
  )
  const scopeKey = `${auth.userId}:${activeTenant?.id ?? 'no-tenant'}`
  useLayoutEffect(() => {
    return () => {
      void session.client.cancelQueries({
        queryKey: ['pole', session.identity, session.id, api.baseUrl, activeTenant?.id],
      })
    }
  }, [session, api.baseUrl, activeTenant?.id])
  const currentScope = useRef(scopeKey)
  useLayoutEffect(() => {
    currentScope.current = scopeKey
  }, [scopeKey])
  const [searchScope, setSearchScope] = useState(scopeKey)
  if (searchScope !== scopeKey) {
    setSearchScope(scopeKey)
    setSearchOpen(false)
  }
  const publish = useCallback(
    (message: string, tone: 'info' | 'error' = 'info') => {
      if (currentScope.current === scopeKey) setNotification({ message, tone, scopeKey })
    },
    [scopeKey],
  )
  const clearNotification = useCallback(() => setNotification(null), [])
  const {
    route,
    view,
    page,
    navigation,
    open,
    write,
    runGuarded,
    dirtyLabels,
    pending,
    setPending,
  } = useConsoleNavigation(registry, scopeKey, clearNotification)
  const selectTenant = (id: string, keepPage = false) => {
    if (id === activeTenant?.id) return
    runGuarded(() => {
      clearNotification()
      tenants.selectTenant(id)
      // A resource belongs to one tenant, so its page is left for the list.
      if (!keepPage && 'viewId' in route) write(navigation.href(route.viewId))
    })
  }
  // Permissions come only from the API's effective access; a role name never authorizes an action.
  const tenantContext: AppServices['tenant'] = {
    active: activeTenant,
    can: access.can,
    accessUnknown: access.unknown,
    others: tenants.items.filter((tenant) => tenant.id !== activeTenant?.id),
    openPageIn: (id) => selectTenant(id, true),
  }
  useEffect(() => {
    document.documentElement.dataset.theme = theme
    try {
      localStorage.setItem('pole.console.theme', theme)
    } catch {
      /* The theme remains usable in memory. */
    }
  }, [theme])
  useEffect(() => {
    const shortcut = (event: KeyboardEvent) => {
      if (activeTenant && (event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault()
        setSearchOpen((current) => !current)
      }
    }
    window.addEventListener('keydown', shortcut)
    return () => window.removeEventListener('keydown', shortcut)
  }, [activeTenant])

  const services: AppServices = {
    auth,
    api: { ...api, tenantId: activeTenant?.id },
    tenant: tenantContext,
    navigation,
    theme: { value: theme, set: setTheme },
    notifications: { publish },
    resourceTypes: registry.resourceTypes,
  }
  const zeroTenantAccess = tenants.status === 'success' && tenants.items.length === 0
  // Hides unusable views from navigation; a deep link still opens the view, which explains access.
  const viewAvailable = (item: AppView) => item.available?.({ auth, tenant: tenantContext }) ?? true
  const permitted = view && (view.access === 'authenticated' || (!zeroTenantAccess && activeTenant))
  const commands = permitted
    ? registry.commands.filter(
        (command) =>
          command.surface !== 'palette' &&
          command.viewId === view.id &&
          (command.available?.({
            auth,
            tenant: tenantContext,
            resourceTypes: registry.resourceTypes,
            location: navigation,
          }) ??
            true),
      )
    : []

  return (
    <AppContext.Provider value={services}>
      <div
        className="app-shell"
        onClick={(event: MouseEvent) => {
          const href = clickedConsoleHref(event)
          if (!href) return
          event.preventDefault()
          open(href)
        }}
      >
        <a className="skip-link" href="#app-content">
          Skip to content
        </a>
        <aside className="app-shell__side-nav">
          <div className="side-nav">
            <div className="side-nav__brand">
              <span className="side-nav__brand-mark" aria-hidden="true">
                P
              </span>
              <div>
                <p className="side-nav__eyebrow">Control plane</p>
                <p className="side-nav__title">Pole</p>
              </div>
            </div>
            <nav className="side-nav__menu" aria-label="Primary">
              {registry.views
                .filter(
                  (item) => (!zeroTenantAccess || item.access !== 'tenant') && viewAvailable(item),
                )
                .map((item) => (
                  <a
                    key={item.id}
                    className={`side-nav__item${item === view ? ' is-active' : ''}`}
                    aria-current={item === view ? 'page' : undefined}
                    href={navigation.href(item.id)}
                  >
                    {item.label}
                  </a>
                ))}
            </nav>
            {activeTenant &&
              registry.navigationPanels.map(({ id, component: Panel }) => (
                <Panel key={`${scopeKey}:${id}`} />
              ))}
          </div>
        </aside>
        <div className="app-shell__workspace">
          <header className="app-shell__top-band">
            <TopBandPlaceholder
              tenants={tenants.items}
              activeTenantId={activeTenant?.id ?? ''}
              status={tenants.status}
              error={tenants.error}
              onSelectTenant={selectTenant}
            />
            <div className="ui-header-actions">
              {activeTenant && (
                <Button
                  onClick={() => setSearchOpen(true)}
                  aria-label="Search and commands"
                  aria-keyshortcuts="Control+k Meta+k"
                >
                  Search <kbd>⌘/Ctrl K</kbd>
                </Button>
              )}
              <Button
                aria-label={`Switch to ${theme === 'light' ? 'dark' : 'light'} theme`}
                onClick={() => setTheme(theme === 'light' ? 'dark' : 'light')}
              >
                {theme === 'light' ? 'Dark theme' : 'Light theme'}
              </Button>
              {auth.userName && <span className="ui-header-actions__user">{auth.userName}</span>}
              <Button onClick={() => runGuarded(auth.logout)}>Log out</Button>
            </div>
          </header>
          <main id="app-content" className="app-shell__content" tabIndex={-1}>
            {notification?.scopeKey === scopeKey && (
              <div className="ui-notification">
                <Notice tone={notification.tone}>{notification.message}</Notice>
                <Button aria-label="Dismiss notification" onClick={() => setNotification(null)}>
                  Dismiss
                </Button>
              </div>
            )}
            {commands.length > 0 && (
              <div className="ui-view-bar">
                <span>{view?.label ?? 'Unavailable view'}</span>
                <div className="row-actions">
                  {commands.map((command) => (
                    <Button key={command.id} onClick={() => command.run(services)}>
                      {command.label}
                    </Button>
                  ))}
                </div>
              </div>
            )}
            {!view ? (
              <EmptyState
                title={
                  route.kind === 'unknown-type'
                    ? 'This resource provider is unavailable.'
                    : 'Page not found.'
                }
                error={route.kind === 'unknown-type'}
              >
                {route.kind === 'unknown-type' && (
                  <p>
                    The UI for {route.resourceTypeId} is not registered. This link does not grant
                    resource access.
                  </p>
                )}
                <a href={navigation.href(registry.views[0].id)}>Open overview</a>
              </EmptyState>
            ) : !permitted ? (
              <EmptyState
                title={
                  zeroTenantAccess
                    ? 'No tenant access'
                    : tenants.status === 'loading'
                      ? 'Loading tenants…'
                      : tenants.activeTenantId && tenants.status === 'success'
                        ? 'This tenant is unavailable to your account. Select an available tenant.'
                        : 'Select an available tenant.'
                }
              >
                {zeroTenantAccess && <p>Ask a tenant owner or administrator for an invitation.</p>}
                {tenants.status === 'error' && tenants.error}
              </EmptyState>
            ) : (
              <ModuleViewBoundary key={`${scopeKey}:${page}`}>
                <Suspense
                  fallback={
                    <div role="status">
                      <EmptyState title="Loading view…" />
                    </div>
                  }
                >
                  <RoutedPage view={view} route={route} />
                </Suspense>
              </ModuleViewBoundary>
            )}
          </main>
        </div>
        {pending?.scopeKey === scopeKey && (
          <ConfirmationDialog
            title="Discard unsaved changes?"
            confirmLabel="Discard and continue"
            onCancel={() => setPending(null)}
            onConfirm={() => {
              pending.run()
              setPending(null)
            }}
          >
            <p>Your changes in {dirtyLabels.join(', ')} will be lost.</p>
          </ConfirmationDialog>
        )}
        {searchOpen && activeTenant && (
          <SearchPalette key={scopeKey} registry={registry} onClose={() => setSearchOpen(false)} />
        )}
      </div>
    </AppContext.Provider>
  )
}

/** The component of the current route. A view without pages shows all of its routes itself. */
function RoutedPage({ view, route }: { view: AppView; route: PageRoute }) {
  const Page = route.kind === 'new' && view.pages ? view.pages.new : view.component
  if (route.kind !== 'resource' || !view.pages) return <Page />
  const { component: Resource, sections } = view.pages.resource
  return <Resource id={route.resourceId} section={route.section ?? sections[0].id} />
}
