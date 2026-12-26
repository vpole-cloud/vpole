// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { inMenu } from '../test/inMenu'
import { describe, expect, it } from 'vitest'
import type { AppView } from './contracts'
import { createAppRegistry } from './moduleRegistry'
import {
  matchRoute,
  movedPath,
  pageKey,
  readWorkspaceSearch,
  reservedSegments,
  resourceRoute,
  routePath,
  viewRoute,
  workspaceSearch,
} from './routes'

const view = (id: string, path: string, rest: Partial<AppView> = {}): AppView => ({
  id,
  label: id,
  path,
  navigation: inMenu,
  component: () => null,
  access: 'tenant',
  ...rest,
})
const pages = {
  new: () => null,
  resource: {
    component: () => null,
    sections: [
      { id: 'overview', label: 'Overview' },
      { id: 'configuration', label: 'Configuration' },
      { id: 'runs', label: 'Runs', items: true },
    ],
  },
}
const databases = view('databases', '/databases', { pages })
const caches = view('caches', '/caches', { workspace: { defaultSection: 'overview' } })
const views = [
  view('home', '/'),
  databases,
  caches,
  view('members', '/members'),
  view('admin-storage', '/admin/storage'),
]
const types = [{ id: 'pole/database', label: 'Database', viewId: 'databases' }]

describe('matchRoute and routePath', () => {
  it.each([
    ['/', { kind: 'list', viewId: 'home' }],
    ['/databases', { kind: 'list', viewId: 'databases' }],
    ['/databases/new', { kind: 'new', viewId: 'databases' }],
    ['/databases/db-1', { kind: 'resource', viewId: 'databases', resourceId: 'db-1' }],
    [
      '/databases/db-1/configuration',
      { kind: 'resource', viewId: 'databases', resourceId: 'db-1', section: 'configuration' },
    ],
    [
      '/databases/db-1/runs/run%201',
      {
        kind: 'resource',
        viewId: 'databases',
        resourceId: 'db-1',
        section: 'runs',
        item: 'run 1',
      },
    ],
    [
      '/caches/c-1/anything',
      { kind: 'resource', viewId: 'caches', resourceId: 'c-1', section: 'anything' },
    ],
    ['/admin/storage', { kind: 'list', viewId: 'admin-storage' }],
  ] as const)('reads %s and writes the same address', (path, route) => {
    expect(matchRoute(views, path)).toEqual(route)
    expect(routePath(views, route)).toBe(path)
  })

  it.each([
    '/unknown',
    '/members/someone',
    '/admin',
    '/databases/new/overview',
    '/databases/db-1/no-such-section',
    '/databases/db-1/overview/more',
    '/databases/db-1/configuration/more',
    '/databases/db-1/runs/run-1/more',
    '/databases/db-1/runs/%E0%A4%A',
    '/caches/c-1/anything/more',
    '/databases/%E0%A4%A',
  ])('does not know %s', (path) => {
    expect(matchRoute(views, path)).toEqual({ kind: 'not-found' })
  })

  it('leaves the first section out of the address and still reads it', () => {
    const route = viewRoute('databases', 'db-1', 'overview')
    expect(routePath(views, route)).toBe('/databases/db-1')
    expect(matchRoute(views, '/databases/db-1/overview')).toEqual(route)
  })

  it('names the type of a resource that no module registers', () => {
    const route = resourceRoute(types, { resourceTypeId: 'other/thing', resourceId: 'x' })
    const [path, search] = routePath(views, route).split('?')
    expect(matchRoute(views, path, `?${search}`)).toEqual({
      kind: 'unknown-type',
      resourceTypeId: 'other/thing',
    })
  })
})

describe('pageKey', () => {
  const key = (path: string) => pageKey(views, matchRoute(views, path))
  it('is one page for all sections of a resource, and another for each resource', () => {
    expect(key('/databases/a')).toBe(key('/databases/a/configuration'))
    expect(
      new Set(['/databases', '/databases/new', '/databases/a', '/databases/b'].map(key)).size,
    ).toBe(4)
  })
  it('is one page for a view that keeps its resources in tabs', () => {
    expect(key('/caches/a')).toBe(key('/caches/b/configuration'))
    expect(key('/caches')).toBe(key('/caches/new'))
  })
})

describe('selection of a view with tabs', () => {
  it.each(['/caches', '/caches/new', '/caches/c-1', '/caches/c-1/configuration'])(
    'keeps %s through its query parameters',
    (path) => {
      const search = workspaceSearch(caches, matchRoute(views, path), '?page=2')
      const read = readWorkspaceSearch(caches, new URLSearchParams(search))
      expect(routePath(views, read.route) + read.search).toBe(`${path}?page=2`)
    },
  )
  it('does not take a selection or a tenant from the address query', () => {
    const search = workspaceSearch(
      caches,
      matchRoute(views, '/caches/c-1'),
      '?resource=other&section=x&tenant=beta',
    )
    expect(Object.fromEntries(new URLSearchParams(search))).toEqual({
      resource: 'c-1',
      section: 'overview',
    })
  })
})

it('has no creation page for a view whose entries the console cannot create', () => {
  const guide: AppView = {
    ...view('guide', '/guide'),
    pages: {
      resource: { component: () => null, sections: [{ id: 'article', label: 'Article' }] },
    },
  }
  expect(matchRoute([guide], '/guide/new')).toEqual({ kind: 'not-found' })
  expect(matchRoute([guide], '/guide/redis')).toEqual({
    kind: 'resource',
    viewId: 'guide',
    resourceId: 'redis',
  })
})

describe('registered paths', () => {
  const register = (...entries: AppView[]) => createAppRegistry([{ id: 'test', views: entries }])
  it.each(reservedSegments.filter((segment) => /^[a-z-]+$/.test(segment)))(
    'rejects the reserved path /%s',
    (segment) => {
      expect(() => register(view('a', `/${segment}`))).toThrow('reserved path')
      expect(() => register(view('a', `/${segment}/below`))).toThrow('reserved path')
    },
  )
  it.each(['databases', '/Databases', '/databases/', '/.well-known', '/config.js'])(
    'rejects the malformed path %s',
    (path) => {
      expect(() => register(view('a', path))).toThrow('invalid path')
    },
  )
  it('rejects one path for two views', () => {
    expect(() => register(view('a', '/same'), view('b', '/same'))).toThrow(
      'Duplicate app view path',
    )
  })
})

describe('movedPath', () => {
  const moving = [
    view('home', '/'),
    view('services', '/services', {
      pages: {
        ...pages,
        resource: {
          ...pages.resource,
          moved: (section, fragment) =>
            section === 'history'
              ? { section: 'runs', ...(fragment && { item: fragment }) }
              : section === 'start'
                ? { section: 'overview' }
                : undefined,
        },
      },
    }),
    databases,
  ]

  it.each([
    ['/services/a/history', '', '/services/a/runs'],
    ['/services/a/history', '#run-1', '/services/a/runs/run-1'],
    ['/services/a/start', '', '/services/a'],
    ['/services/a/runs', '', null],
    ['/services/a', '', null],
    ['/services/a/history/more', '', null],
    ['/databases/a/history', '', null],
    ['/', '#history', null],
  ])('of %s%s is %s', (path, fragment, expected) => {
    expect(movedPath(moving, path, fragment)).toBe(expected)
  })
})
