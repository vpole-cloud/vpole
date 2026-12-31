// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { administrationGroups, type AppModule, type AppRegistry } from './contracts'
import { reservedSegments } from './routes'
import { catalogId, createId } from './resourceIds'

export function createAppRegistry(modules: readonly AppModule[]): AppRegistry {
  const assertUnique = (category: string, entries: readonly { id: string }[]) => {
    const ids = new Set<string>()
    for (const entry of entries) {
      if (!entry.id.trim()) throw new Error(`App ${category} registration needs an identifier.`)
      if (ids.has(entry.id)) throw new Error(`Duplicate app ${category} identifier: ${entry.id}`)
      ids.add(entry.id)
    }
  }

  assertUnique('module', modules)
  const views = modules.flatMap((module) => module.views)
  const resourceTypes = modules.flatMap((module) => module.resourceTypes ?? [])
  const commands = modules.flatMap((module) => module.commands ?? [])
  assertUnique('view', views)
  assertUnique('resource type', resourceTypes)
  assertUnique('command', commands)
  const articles = modules.flatMap((module) => module.articles ?? [])
  assertUnique('article', articles)
  for (const { id } of articles)
    // The shell gives the IDs of the list and of the creation page another meaning.
    if (!/^[a-z][a-z0-9-]*$/.test(id) || ['new', catalogId, createId].includes(id))
      throw new Error(`App article has an invalid identifier: ${id}`)
  const paths = new Set<string>()
  for (const { id, path } of views) {
    if (!/^\/([a-z0-9-]+(\/[a-z0-9-]+)*)?$/.test(path))
      throw new Error(`App view ${id} has an invalid path: ${path}`)
    if (reservedSegments.some((segment) => segment === path.split('/')[1]))
      throw new Error(`App view ${id} uses a reserved path: ${path}`)
    if (paths.has(path)) throw new Error(`Duplicate app view path: ${path}`)
    paths.add(path)
  }
  for (const { id, path, access, navigation } of views) {
    const inArea = access === 'platform'
    const inAreaMenu =
      'group' in navigation && administrationGroups.some((group) => group === navigation.group)
    if (path.startsWith('/admin/') !== inArea || ('group' in navigation && inAreaMenu !== inArea))
      throw new Error(
        `App view ${id} must have the address, the menu and the access of the same area.`,
      )
  }
  const viewIds = new Set(views.map((view) => view.id))
  for (const contribution of [...resourceTypes, ...commands, ...articles]) {
    if (!viewIds.has(contribution.viewId)) {
      throw new Error(
        `App registration ${contribution.id} references missing view ${contribution.viewId}.`,
      )
    }
  }
  for (const { id, navigation, access } of views) {
    if (!('within' in navigation)) continue
    // The menu marks the entry of the outer view, so that one needs an entry of its own.
    const outer = views.find((view) => view.id === navigation.within)
    if (!outer || !('group' in outer.navigation))
      throw new Error(
        `App view ${id} is within ${navigation.within}, which has no entry in the menu.`,
      )
    if ((outer.access === 'platform') !== (access === 'platform'))
      throw new Error(`App view ${id} is within ${navigation.within}, which is in another area.`)
  }
  return {
    views,
    resourceTypes,
    commands,
    articles,
  }
}
