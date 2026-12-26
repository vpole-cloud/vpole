// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppRegistry, AppView, ResourceIdentity } from './contracts'
import { catalogId, createId, validResourceId } from './workspaceState'

/** What a console path names. A resource route without a section means its first section. */
export type PageRoute =
  | { kind: 'list'; viewId: string }
  | { kind: 'new'; viewId: string }
  | {
      kind: 'resource'
      viewId: string
      resourceId: string
      section?: string
      /** One entry of the section, such as a run. Only a section with `items` has them. */
      item?: string
    }
  /** A link to a resource whose type no module registers. */
  | { kind: 'unknown-type'; resourceTypeId: string }
  | { kind: 'not-found' }

/**
 * First path segments that never reach a console page: the ingress sends some of them to the server,
 * the console image answers others itself, and the rest are the console's pages outside the shell.
 */
export const reservedSegments = [
  'api',
  'private-access',
  '.well-known',
  'assets',
  'healthz',
  'config.js',
  'invitations',
  'signed-out',
  'sandbox',
  'unavailable-resource',
] as const

const newSegment = 'new'
const unknownTypePath = '/unavailable-resource'

/** The address that took the place of an earlier section of a resource; null for every other address. */
export function movedPath(views: readonly AppView[], pathname: string, fragment: string) {
  const segments = segmentsOf(pathname).map(decode)
  for (const view of views) {
    const own = segmentsOf(view.path)
    const [resourceId, section, ...rest] = segments.slice(own.length)
    if (
      !own.length ||
      !own.every((segment, index) => segments[index] === segment) ||
      !resourceId ||
      !section ||
      rest.length ||
      !validResourceId(resourceId)
    )
      continue
    const place = view.pages?.resource.moved?.(section, fragment.replace(/^#/, ''))
    if (place) return routePath(views, viewRoute(view.id, resourceId, place.section, place.item))
  }
  return null
}

const segmentsOf = (path: string) => path.split('/').filter(Boolean)
const decode = (segment: string) => {
  try {
    return decodeURIComponent(segment)
  } catch {
    return null
  }
}

/** Whether a view has pages below its own path. */
const hasResources = (view: AppView) => Boolean(view.pages ?? view.workspace)

export function matchRoute(views: readonly AppView[], pathname: string, search = ''): PageRoute {
  if (pathname === unknownTypePath)
    return {
      kind: 'unknown-type',
      resourceTypeId: new URLSearchParams(search).get('type') ?? '',
    }
  const segments = segmentsOf(pathname).map(decode)
  const matches = (view: AppView) => {
    const own = segmentsOf(view.path)
    return (
      own.every((segment, index) => segments[index] === segment) &&
      (own.length === segments.length || (own.length > 0 && hasResources(view)))
    )
  }
  const view = views
    .filter(matches)
    .sort((a, b) => segmentsOf(b.path).length - segmentsOf(a.path).length)[0]
  if (!view) return { kind: 'not-found' }
  const viewId = view.id
  const [resourceId, section, item, ...rest] = segments.slice(segmentsOf(view.path).length)
  if (resourceId === undefined) return { kind: 'list', viewId }
  if (
    resourceId === null ||
    section === null ||
    item === null ||
    rest.length ||
    !validResourceId(resourceId)
  )
    return { kind: 'not-found' }
  if (resourceId === newSegment)
    return section === undefined && (view.workspace || view.pages?.new)
      ? { kind: 'new', viewId }
      : { kind: 'not-found' }
  if (
    section !== undefined &&
    view.pages &&
    !view.pages.resource.sections.some(({ id }) => id === section)
  )
    return { kind: 'not-found' }
  if (
    item !== undefined &&
    !view.pages?.resource.sections.some(({ id, items }) => id === section && items)
  )
    return { kind: 'not-found' }
  return {
    kind: 'resource',
    viewId,
    resourceId,
    ...(section === undefined ? {} : { section }),
    ...(item === undefined ? {} : { item }),
  }
}

const defaultSection = (view: AppView) =>
  view.pages?.resource.sections[0].id ?? view.workspace?.defaultSection

export function routePath(views: readonly AppView[], route: PageRoute): string {
  if (route.kind === 'unknown-type')
    return `${unknownTypePath}?${new URLSearchParams({ type: route.resourceTypeId })}`
  if (route.kind === 'not-found') return '/'
  const view = views.find(({ id }) => id === route.viewId)
  if (!view) throw new Error(`Unknown app view: ${route.viewId}`)
  if (route.kind === 'list' || !hasResources(view)) return view.path
  if (route.kind === 'new') return `${view.path}/${newSegment}`
  const section =
    route.section && route.section !== defaultSection(view)
      ? `/${encodeURIComponent(route.section)}`
      : ''
  const item = section && route.item ? `/${encodeURIComponent(route.item)}` : ''
  return `${view.path}/${encodeURIComponent(route.resourceId)}${section}${item}`
}

/** The page a resource link leads to. The IDs `catalog` and `create` name the list and the form. */
export function resourceRoute(
  resourceTypes: AppRegistry['resourceTypes'],
  { resourceTypeId, resourceId, section, item }: ResourceIdentity,
): PageRoute {
  const viewId = resourceTypes.find((type) => type.id === resourceTypeId)?.viewId
  return viewId
    ? viewRoute(viewId, resourceId, section, item)
    : { kind: 'unknown-type', resourceTypeId }
}

export function viewRoute(
  viewId: string,
  resourceId = catalogId,
  section?: string,
  item?: string,
): PageRoute {
  if (resourceId === catalogId) return { kind: 'list', viewId }
  if (resourceId === createId) return { kind: 'new', viewId }
  return { kind: 'resource', viewId, resourceId, section, ...(item === undefined ? {} : { item }) }
}

export const viewIdOf = (route: PageRoute) => ('viewId' in route ? route.viewId : '')

/**
 * Identifies the mounted page. Moving to another key leaves the page, so the console asks about
 * unsaved changes and mounts the next page afresh. Sections of one resource share a key. A view that
 * still keeps its resources in tabs is one page.
 */
export function pageKey(views: readonly AppView[], route: PageRoute): string {
  if (route.kind === 'unknown-type') return `unknown-type:${route.resourceTypeId}`
  if (route.kind === 'not-found') return 'not-found'
  const view = views.find(({ id }) => id === route.viewId)
  if (!view?.pages) return route.viewId
  return route.kind === 'resource'
    ? `${route.viewId}:resource:${route.resourceId}`
    : `${route.viewId}:${route.kind}`
}

// Views that keep resources in workspace tabs read their selection from query parameters. These two
// functions translate it to and from the path, until the last such view has pages of its own.
const selection = ['resource', 'section', 'resourceType', 'view', 'tenant']

export function workspaceSearch(view: AppView | undefined, route: PageRoute, search: string) {
  if (!view?.workspace) return search
  const params = new URLSearchParams(search)
  for (const key of selection) params.delete(key)
  params.set(
    'resource',
    route.kind === 'resource' ? route.resourceId : route.kind === 'new' ? createId : catalogId,
  )
  if (route.kind === 'resource')
    params.set('section', route.section ?? view.workspace.defaultSection)
  return `?${params}`
}

export function readWorkspaceSearch(
  view: AppView,
  params: URLSearchParams,
): { route: PageRoute; search: string } {
  const query = new URLSearchParams(params)
  const route = view.workspace
    ? viewRoute(view.id, query.get('resource') ?? undefined, query.get('section') ?? undefined)
    : viewRoute(view.id)
  if (view.workspace) for (const key of selection) query.delete(key)
  return { route, search: query.size ? `?${query}` : '' }
}
