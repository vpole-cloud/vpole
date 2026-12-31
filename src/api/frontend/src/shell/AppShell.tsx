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
import type { useTenants } from '../hooks/useTenants'
import { useTenantAccess } from '../hooks/useTenantAccess'
import { AppContext } from './AppContext'
import { guideViewId } from './articles'
import { Button, ConfirmationDialog, EmptyState, Notice } from '../ui/components'
import { LogoMark } from '../ui/Logo'
import {
  administrationGroups,
  navigationGroups,
  type AppRegistry,
  type AppServices,
  type AppView,
} from './contracts'
import { Introduction } from './Introduction'
import { IntroductionContext, shellPart, useIntroduction } from './introductionSteps'
import { NoTenantPage } from './NoTenantPage'
import { matchRoute, pageKey, viewIdOf, type PageRoute } from './routes'
import { SearchPalette } from './SearchPalette'
import { NavigationDrawer } from './NavigationDrawer'
import { AdministrationPlace, SideNav } from './SideNav'
import './shell.css'
import { forgetTenantPage, readTenantPage, storeTenantPage } from './tabTenant'
import { TenantMenu } from './TenantMenu'
import { initialTheme, showTheme, storeTheme } from './theme'
import { UserMenu } from './UserMenu'
import { MenuIcon, SearchIcon, SettingsIcon } from '../ui/icons'
import { firstAdministrationView, viewAvailable } from './viewAccess'
import { ModuleViewBoundary } from './ModuleViewBoundary'
import { clickedConsoleHref, useConsoleNavigation } from './useConsoleNavigation'

interface AppShellProps {
  registry: AppRegistry
  auth: AppServices['auth']
  api: AppServices['api']
  tenants: ReturnType<typeof useTenants>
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
  const [menuOpen, setMenuOpen] = useState(false)
  const closeMenu = useCallback(() => setMenuOpen(false), [])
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
    navigation: consoleNavigation,
    open,
    write,
    runGuarded,
    dirtyLabels,
    pending,
    setPending,
  } = useConsoleNavigation(registry, scopeKey, clearNotification)
  // The page that the link back from the administration area opened.
  const [returned, setReturned] = useState({ to: '', reached: false })
  // Leaving that page ends it. A later visit to the same address is an ordinary one.
  if (returned.to && returned.reached !== (returned.to === page))
    setReturned(returned.reached ? { to: '', reached: false } : { ...returned, reached: true })
  const navigation = { ...consoleNavigation, returned: returned.to === page }
  const introduction = useIntroduction(auth.userId, `${scopeKey}:${page}`)
  const introducing = Boolean(introduction.shown)
  const showsMenu = introduction.shown?.steps[introduction.shown.index].inMenu
  const selectTenant = (id: string, keepPage = false) => {
    if (id === activeTenant?.id) return
    runGuarded(() => {
      clearNotification()
      tenants.selectTenant(id)
      // A resource belongs to one tenant, so its page is left for the list. An article belongs to none.
      if (!keepPage && 'viewId' in route && view?.access === 'tenant')
        write(navigation.href(route.viewId))
    })
  }
  // Permissions come only from the API's effective access; a role name never authorizes an action.
  const tenantContext: AppServices['tenant'] = {
    active: activeTenant,
    none: Boolean(tenants.none),
    can: access.can,
    accessUnknown: access.unknown,
    others: tenants.items.filter((tenant) => tenant.id !== activeTenant?.id),
    openPageIn: (id) => selectTenant(id, true),
  }
  // A new page starts at its top, also the same page in another tenant. Focus follows when the control
  // that opened it is gone. The first tenant of a session arrives after the page and changes nothing.
  const tenantId = activeTenant?.id
  const shown = useRef({ page, tenantId })
  /** The console itself chose the page, so the reader has left nothing. */
  const redirected = useRef(false)
  // Before the effects of the page, which can then show another place, such as a section of an article.
  useLayoutEffect(() => {
    const previous = shown.current
    shown.current = { page, tenantId }
    if (redirected.current) {
      redirected.current = false
      return
    }
    if (previous.page === page && (!previous.tenantId || previous.tenantId === tenantId)) return
    window.scrollTo?.(0, 0)
    if (document.activeElement === document.body)
      document.getElementById('app-content')?.focus({ preventScroll: true })
  }, [page, tenantId])
  // Known from the last answer, so a background read or its failure does not replace the page.
  const zeroTenantAccess = Boolean(tenants.none)
  const noTenantPage = view?.access === 'tenant' ? tenants.none : undefined
  const administrationView = auth.isPlatformAdmin
    ? firstAdministrationView(registry.views)
    : undefined
  // Without a tenant only the area is left for the menu, also beside an article.
  const inAdministration = Boolean(
    administrationView && (view?.access === 'platform' || zeroTenantAccess),
  )
  // An administrator without a tenant starts in the area. The page without a tenant is for everybody else.
  const startHref =
    zeroTenantAccess && administrationView && view?.path === '/'
      ? navigation.href(administrationView.id)
      : ''
  useLayoutEffect(() => {
    if (!startHref) return
    redirected.current = true
    write(startHref, true)
  }, [startHref, write])
  // The page without a tenant names itself.
  const title = noTenantPage
    ? undefined
    : [view?.label, inAdministration ? 'Administration' : activeTenant?.name, 'vPole']
        .filter(Boolean)
        .join(' · ')
  useEffect(() => {
    if (title) document.title = title
  }, [title])
  useEffect(() => {
    showTheme(theme)
    storeTheme(theme)
  }, [theme])
  useEffect(() => {
    const shortcut = (event: KeyboardEvent) => {
      if (activeTenant && (event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault()
        // Search would open above the introduction.
        if (introducing) return
        setSearchOpen((current) => !current)
      }
    }
    window.addEventListener('keydown', shortcut)
    return () => window.removeEventListener('keydown', shortcut)
  }, [activeTenant, introducing])

  const services: AppServices = {
    auth,
    api: { ...api, tenantId: activeTenant?.id },
    tenant: tenantContext,
    navigation,
    theme: { value: theme, set: setTheme },
    notifications: { publish },
    resourceTypes: registry.resourceTypes,
    views: registry.views,
    articles: registry.articles,
  }
  // The one check of the area: without the role its page is not even mounted, so it requests nothing.
  const needsPlatformRole = view?.access === 'platform' && !auth.isPlatformAdmin
  const permitted =
    view &&
    !needsPlatformRole &&
    (view.access !== 'tenant' || (!zeroTenantAccess && Boolean(activeTenant)))
  const showsTenantPage = permitted && view.access === 'tenant'
  const [tenantPage, setTenantPage] = useState(readTenantPage)
  const address = `${window.location.pathname}${window.location.search}`
  if (showsTenantPage && (tenantPage?.owner !== scopeKey || tenantPage.address !== address))
    setTenantPage({ owner: scopeKey, address })
  useEffect(() => {
    // While the tenants load, nothing is known about the owner yet.
    if (!tenantId && !zeroTenantAccess) return
    if (inAdministration && tenantPage?.owner === scopeKey) storeTenantPage(tenantPage)
    else forgetTenantPage()
  }, [inAdministration, tenantId, zeroTenantAccess, tenantPage, scopeKey])
  /** The remembered page of the tenant, or its overview when there is none or the console lost it. */
  const tenantPageHref = () => {
    const { origin } = window.location
    const { pathname, search } = new URL(
      tenantPage?.owner === scopeKey ? tenantPage.address : '/',
      origin,
    )
    const viewId = viewIdOf(matchRoute(registry.views, pathname, search))
    return registry.views.some(({ id, access }) => id === viewId && access === 'tenant')
      ? pathname + search
      : '/'
  }
  const back =
    inAdministration && activeTenant
      ? { href: tenantPageHref(), tenant: activeTenant.name }
      : undefined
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

  const openLink = (event: MouseEvent) => {
    const href = clickedConsoleHref(event)
    if (!href) return
    event.preventDefault()
    closeMenu()
    if (href === back?.href)
      setReturned({
        to: pageKey(matchRoute(registry.views, ...splitAddress(href))),
        reached: false,
      })
    open(href)
  }
  if (noTenantPage) {
    const guide = registry.views.find((item) => item.id === guideViewId)
    return (
      <div onClick={openLink}>
        <NoTenantPage
          email={auth.email}
          none={noTenantPage}
          administrationHref={administrationView && navigation.href(administrationView.id)}
          guideHref={guide && navigation.href(guide.id)}
          onSignOut={() => runGuarded(auth.logout)}
        />
      </div>
    )
  }

  const sideNav = (
    <SideNav
      groups={inAdministration ? administrationGroups : navigationGroups}
      views={registry.views.filter(
        // Hides unusable views; a deep link still opens the view, which explains access.
        (item) =>
          (!zeroTenantAccess || item.access !== 'tenant') &&
          viewAvailable(item, { auth, tenant: tenantContext }),
      )}
      current={view}
      href={navigation.href}
      place={
        inAdministration ? (
          <AdministrationPlace />
        ) : (
          <TenantMenu
            tenants={tenants}
            onSelect={(id) => {
              closeMenu()
              selectTenant(id)
            }}
          />
        )
      }
      back={back}
      footer={
        administrationView &&
        !inAdministration && (
          <a className="side-nav__item" href={navigation.href(administrationView.id)}>
            <SettingsIcon />
            Administration
          </a>
        )
      }
    />
  )

  const menu = !zeroTenantAccess || inAdministration

  return (
    <AppContext.Provider value={services}>
      <div
        className={`app-shell${menu ? '' : ' app-shell--no-menu'}${showsMenu ? ' app-shell--show-menu' : ''}`}
        onClick={openLink}
      >
        <a className="skip-link" href="#app-content">
          Skip to content
        </a>
        {menu && <aside className="app-shell__side-nav">{sideNav}</aside>}
        {menu && menuOpen && <NavigationDrawer onClose={closeMenu}>{sideNav}</NavigationDrawer>}
        <div className="app-shell__workspace">
          <header className="app-shell__top-band">
            {menu ? (
              <button
                type="button"
                className="button app-shell__menu-button"
                aria-haspopup="dialog"
                onClick={() => setMenuOpen(true)}
              >
                <MenuIcon />
                Menu
              </button>
            ) : (
              <a className="app-shell__brand" href="/">
                <LogoMark />
                vPole
              </a>
            )}
            <span className="app-shell__tenant">
              {inAdministration ? 'Administration' : activeTenant?.name}
            </span>
            {activeTenant && (
              <button
                type="button"
                className="app-shell__search"
                onClick={() => setSearchOpen(true)}
                aria-label="Search and commands"
                aria-keyshortcuts="Control+k Meta+k"
                {...shellPart('search')}
              >
                <SearchIcon />
                <span>Search</span>
                <kbd>⌘/Ctrl K</kbd>
              </button>
            )}
            {registry.views.map(({ id, label, navigation: place }) =>
              'topBar' in place ? (
                <a
                  key={id}
                  className="app-shell__link"
                  href={navigation.href(id)}
                  aria-current={id === view?.id ? 'page' : undefined}
                  {...shellPart(`view-${id}`)}
                >
                  <place.icon />
                  <span>{label}</span>
                </a>
              ) : null,
            )}
            <UserMenu
              auth={auth}
              theme={services.theme}
              onSignOut={() => runGuarded(auth.logout)}
            />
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
            ) : needsPlatformRole ? (
              <EmptyState title="This page needs a platform administrator.">
                <p>Your account does not have this role.</p>
                <a href="/">Open overview</a>
              </EmptyState>
            ) : !permitted ? (
              <EmptyState
                title={
                  tenants.status === 'loading'
                    ? 'Loading tenants…'
                    : tenants.activeTenantId && tenants.status === 'success'
                      ? 'This tenant is unavailable to your account. Select an available tenant.'
                      : 'Select an available tenant.'
                }
              >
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
                  <IntroductionContext
                    value={activeTenant && !inAdministration ? introduction.start : null}
                  >
                    <RoutedPage view={view} route={route} />
                  </IntroductionContext>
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
        {introduction.shown && (
          <Introduction
            steps={introduction.shown.steps}
            index={introduction.shown.index}
            onMove={introduction.move}
            onClose={introduction.close}
            onFinish={introduction.finish}
          />
        )}
        {searchOpen && activeTenant && (
          <SearchPalette key={scopeKey} registry={registry} onClose={() => setSearchOpen(false)} />
        )}
      </div>
    </AppContext.Provider>
  )
}

const splitAddress = (address: string): [pathname: string, search: string] => {
  const { pathname, search } = new URL(address, window.location.origin)
  return [pathname, search]
}

/** The component of the current route. A view without pages shows all of its routes itself. */
function RoutedPage({ view, route }: { view: AppView; route: PageRoute }) {
  const Page = (route.kind === 'new' && view.pages?.new) || view.component
  if (route.kind !== 'resource' || !view.pages) return <Page />
  const { component: Resource, sections } = view.pages.resource
  return (
    <Resource id={route.resourceId} section={route.section ?? sections[0].id} item={route.item} />
  )
}
