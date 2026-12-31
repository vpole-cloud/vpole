// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { DeploymentStatus } from '../operations/deploymentStatus'

/** Resources that use others. Every other type with a deployment is used by them. */
const applicationTypes = ['pole/web-service', 'pole/function-app']
const dataTypes = ['pole/postgresql', 'pole/redis', 'pole/seaweedfs']
export const isApplication = (type: string) => applicationTypes.includes(type)
/** Whether a resource of this type runs, so that it has a state and a place on the map. */
export const runs = (type: string) => isApplication(type) || dataTypes.includes(type)

export interface GroupItem {
  key: string
  name: string
  /** The type in words, such as "Web service". */
  kind: string
  type: string
  /** Null for a type without pages in the console. */
  href: string | null
  /** Null when the state could not be read. */
  status: Pick<DeploymentStatus, 'label' | 'tone'> | null
  /** Its owner deleted it and still keeps its data. */
  deleted?: boolean
  /** The name of its group, when it is another one. Its state is not read. */
  otherGroup?: string
}

export interface GroupConnection {
  id: string
  name: string
  from: string
  to: string
  state: 'works' | 'pending' | 'failed'
  failureCode: string | null
}

export type TileColor = 'ready' | 'updating' | 'attention' | 'plain'
export const tileColor = ({ status }: Pick<GroupItem, 'status'>): TileColor => {
  switch (status?.tone) {
    case 'success':
      return 'ready'
    case 'info':
      return 'updating'
    case 'warning':
    case 'danger':
      return 'attention'
    case 'done':
    case 'neutral':
    case undefined:
      // "Deployed" says nothing about the instances, so it is not shown as ready.
      return 'plain'
  }
}

/** The most tiles in one column. */
export const mapRows = 8
/** The most tiles without a connection. */
export const looseTiles = 6

const urgency: Record<TileColor, number> = { attention: 0, updating: 1, plain: 2, ready: 2 }

export interface MapTile {
  item: GroupItem
  /** Connections to resources that the map leaves out. */
  leftOut: number
}

/**
 * The tiles and lines of the map. A column holds `mapRows` tiles: first what needs attention, then what is
 * updating, then the resources with the most connections.
 */
export function groupMap(items: readonly GroupItem[], connections: readonly GroupConnection[]) {
  const of = (key: string) => connections.filter(({ from, to }) => from === key || to === key)
  const names = (one: GroupItem, other: GroupItem) =>
    one.name.localeCompare(other.name, 'en', { numeric: true })
  const choose = (all: GroupItem[], wanted: (item: GroupItem) => number, most = mapRows) =>
    all.length <= most
      ? [...all]
      : [...all]
          .sort(
            (one, other) =>
              urgency[tileColor(one)] - urgency[tileColor(other)] ||
              wanted(other) - wanted(one) ||
              names(one, other),
          )
          .slice(0, most)
  const connected = items.filter((item) => of(item.key).length)
  const left = choose(
    connected.filter((item) => isApplication(item.type)),
    (item) => of(item.key).length,
  ).sort(names)
  const shownLeft = new Set(left.map((item) => item.key))
  const linked = (item: GroupItem) =>
    of(item.key).filter(({ from, to }) => shownLeft.has(from) || shownLeft.has(to)).length
  /** The middle of the resources that use this one, so that fewer lines cross. */
  const middle = (item: GroupItem) => {
    const rows = left.flatMap((user, row) =>
      of(item.key).some(({ from }) => from === user.key) ? [row] : [],
    )
    return rows.length ? rows.reduce((sum, row) => sum + row, 0) / rows.length : mapRows
  }
  const right = choose(
    connected.filter((item) => !isApplication(item.type)),
    linked,
  ).sort((one, other) => middle(one) - middle(other) || names(one, other))
  // A tile without a line would leave a hole in its column, so these stand below.
  const loose = choose(
    items.filter((item) => !of(item.key).length),
    () => 0,
    looseTiles,
  ).sort(names)
  const place = new Map<string, { side: 'left' | 'right'; row: number }>()
  left.forEach((item, row) => place.set(item.key, { side: 'left', row }))
  right.forEach((item, row) => place.set(item.key, { side: 'right', row }))
  const lines = connections.flatMap((connection) => {
    const from = place.get(connection.from)
    const to = place.get(connection.to)
    return from && to ? [{ connection, from, to }] : []
  })
  const tile = (item: GroupItem): MapTile => ({
    item,
    leftOut:
      of(item.key).length -
      lines.filter(({ connection }) => connection.from === item.key || connection.to === item.key)
        .length,
  })
  return {
    left: left.map(tile),
    right: right.map(tile),
    loose: loose.map(tile),
    lines,
    rows: Math.max(left.length, right.length),
    shown: left.length + right.length + loose.length,
  }
}
export type GroupMapModel = ReturnType<typeof groupMap>

/** What a connection does, in words. The server confirms the open network path, not an answer. */
export const connectionStates: Record<
  GroupConnection['state'],
  { label: string; tone: 'done' | 'info' | 'danger' }
> = {
  works: { label: 'Open', tone: 'done' },
  pending: { label: 'Being opened', tone: 'info' },
  failed: { label: 'Does not work', tone: 'danger' },
}
