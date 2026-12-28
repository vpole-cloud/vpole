// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type { AppRegistry, AppServices, ResourceIdentity } from './contracts'
import {
  matchRoute,
  movedPath,
  pageKey,
  readWorkspaceSearch,
  resourceRoute,
  routePath,
  viewIdOf,
  viewRoute,
  workspaceSearch,
} from './routes'

interface PendingNavigation {
  run: () => void
  scopeKey: string
}

const currentIndex = () => {
  const index: unknown = window.history.state?.poleNavigationIndex
  return typeof index === 'number' ? index : undefined
}

/**
 * Owns the console's location, its history and the question about unsaved changes. `scopeKey` names
 * the user and tenant: a page of another scope can neither move the console nor keep it from leaving.
 */
export function useConsoleNavigation(
  { views, resourceTypes }: AppRegistry,
  scopeKey: string,
  onLeave: () => void,
) {
  const readLocation = useCallback(() => {
    const { pathname, search, hash } = window.location
    const moved = movedPath(views, pathname, hash)
    // Before anything reads the address: the entry of the old one becomes that of the new one.
    if (moved) window.history.replaceState(window.history.state, '', moved + search)
    return { route: matchRoute(views, moved ?? pathname, search), search }
  }, [views])
  const [location, setLocation] = useState(readLocation)
  const { route } = location
  const view = views.find(({ id }) => id === viewIdOf(route))
  const page = pageKey(views, route)

  const [unsavedChanges, setUnsavedChanges] = useState<
    Map<symbol, { label: string; scopeKey: string }>
  >(new Map())
  const [pending, setPending] = useState<PendingNavigation | null>(null)
  const [pendingScope, setPendingScope] = useState(scopeKey)
  if (pendingScope !== scopeKey) {
    setPendingScope(scopeKey)
    setPending(null)
  }
  const dirtyLabels = [...unsavedChanges.values()]
    .filter((entry) => entry.scopeKey === scopeKey)
    .map((entry) => entry.label)
  const registerUnsavedChanges = useCallback(
    (label: string) => {
      const registration = Symbol(label)
      setUnsavedChanges((current) => new Map(current).set(registration, { label, scopeKey }))
      return () =>
        setUnsavedChanges((current) => {
          const next = new Map(current)
          next.delete(registration)
          return next
        })
    },
    [scopeKey],
  )
  const runGuarded = (run: () => void) => {
    if (dirtyLabels.length) setPending({ run, scopeKey })
    else run()
  }

  const current = useRef({ scopeKey, page, route })
  useLayoutEffect(() => {
    current.current = { scopeKey, page, route }
  }, [scopeKey, page, route])
  const entry = useRef({ url: window.location.href, index: currentIndex() ?? 0 })
  const restoringHistory = useRef(false)
  useLayoutEffect(() => {
    window.history.replaceState(
      { ...window.history.state, poleNavigationIndex: entry.current.index },
      '',
      window.location.href,
    )
  }, [])

  const write = useCallback(
    (href: string, replace = false) => {
      const url = new URL(href, window.location.origin)
      const oldUrl = new URL(window.location.href)
      if (url.href === oldUrl.href) return
      const index = entry.current.index + (replace ? 0 : 1)
      window.history[replace ? 'replaceState' : 'pushState'](
        { ...window.history.state, poleNavigationIndex: index },
        '',
        url,
      )
      const next = readLocation()
      // Not the requested address, which a moved section has replaced by now.
      entry.current = { url: window.location.href, index }
      setLocation(next)
      // The browser reports a changed fragment only for its own navigation.
      if (url.hash !== oldUrl.hash)
        window.dispatchEvent(
          new HashChangeEvent('hashchange', { oldURL: oldUrl.href, newURL: url.href }),
        )
    },
    [readLocation],
  )
  /** Opens a console address, and asks first when that leaves a page with unsaved changes. */
  const open = (href: string, { replace = false } = {}) => {
    const url = new URL(href, window.location.origin)
    const leaves = pageKey(views, matchRoute(views, url.pathname, url.search)) !== page
    const run = () => {
      if (leaves) onLeave()
      write(href, replace)
    }
    // Replacing a page follows its own accepted save, so nothing is lost.
    if (leaves && !replace) runGuarded(run)
    else run()
  }

  const search = workspaceSearch(view, route, location.search)
  const setSearch = useCallback(
    (params: URLSearchParams, options?: { replace?: boolean }) => {
      // A completion from a page that is no longer shown cannot change the current URL.
      if (!view || current.current.scopeKey !== scopeKey || current.current.page !== page) return
      const next = view.workspace
        ? readWorkspaceSearch(view, params)
        : { route: current.current.route, search: params.size ? `?${params}` : '' }
      write(
        `${routePath(views, next.route)}${next.search}${window.location.hash}`,
        options?.replace,
      )
    },
    [view, views, page, scopeKey, write],
  )

  const href = (viewId: string, resourceId?: string, section?: string, item?: string) =>
    routePath(views, viewRoute(viewId, resourceId, section, item))
  const resourceHref = (resource: ResourceIdentity) => {
    const query = new URLSearchParams({
      ...(resource.group && { group: resource.group }),
      ...resource.query,
    })
    return [
      routePath(views, resourceRoute(resourceTypes, resource)),
      query.size ? `?${query}` : '',
      resource.fragment ? `#${resource.fragment}` : '',
    ].join('')
  }

  useEffect(() => {
    const onPopState = () => {
      if (restoringHistory.current) {
        restoringHistory.current = false
        return
      }
      const next = readLocation()
      const index = currentIndex()
      const leaves = pageKey(views, next.route) !== page
      if (
        leaves &&
        dirtyLabels.length &&
        !window.confirm('Discard unsaved changes and leave this page?')
      ) {
        if (index !== undefined && index !== entry.current.index) {
          restoringHistory.current = true
          window.history.go(entry.current.index - index)
        } else
          window.history.replaceState(
            { ...window.history.state, poleNavigationIndex: entry.current.index },
            '',
            entry.current.url,
          )
        return
      }
      entry.current = { url: window.location.href, index: index ?? 0 }
      setLocation(next)
      if (leaves) onLeave()
    }
    window.addEventListener('popstate', onPopState)
    return () => window.removeEventListener('popstate', onPopState)
  }, [views, readLocation, page, dirtyLabels.length, onLeave])
  useEffect(() => {
    if (!dirtyLabels.length) return
    const onBeforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', onBeforeUnload)
    return () => window.removeEventListener('beforeunload', onBeforeUnload)
  }, [dirtyLabels.length])

  const navigation: AppServices['navigation'] = {
    viewId: viewIdOf(route),
    route,
    search,
    setSearch,
    href,
    goTo: (viewId, resourceId, options) => {
      const address = href(viewId, resourceId)
      if (address !== window.location.pathname) open(address, options)
    },
    openResource: (resource, options) => open(resourceHref(resource), options),
    resourceHref,
    registerUnsavedChanges,
  }
  return {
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
  }
}

/** The console address a plain click on a link opens, or null when the browser should handle it. */
export function clickedConsoleHref(event: {
  target: EventTarget
  defaultPrevented: boolean
  button: number
  ctrlKey: boolean
  metaKey: boolean
  shiftKey: boolean
  altKey: boolean
}): string | null {
  if (
    event.defaultPrevented ||
    event.button !== 0 ||
    event.ctrlKey ||
    event.metaKey ||
    event.shiftKey ||
    event.altKey
  )
    return null
  const link = event.target instanceof Element ? event.target.closest('a') : null
  if (!link?.hasAttribute('href') || link.target || link.hasAttribute('download')) return null
  const url = new URL(link.href)
  if (url.origin !== window.location.origin) return null
  // A fragment of the same page stays with the browser, which scrolls and reports `hashchange`.
  if (
    url.hash &&
    url.pathname === window.location.pathname &&
    url.search === window.location.search
  )
    return null
  return `${url.pathname}${url.search}${url.hash}`
}
