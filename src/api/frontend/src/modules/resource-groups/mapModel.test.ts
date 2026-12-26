// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import type { StatusTone } from '../../ui/components'
import {
  groupMap,
  looseTiles,
  mapRows,
  tileColor,
  type GroupConnection,
  type GroupItem,
} from './mapModel'

const item = (name: string, type: string, tone: StatusTone | null = 'success'): GroupItem => ({
  key: name,
  name,
  kind: type,
  type,
  href: `/${name}`,
  status: tone && { label: tone, tone },
})
const service = (name: string, tone?: StatusTone | null) => item(name, 'pole/web-service', tone)
const database = (name: string, tone?: StatusTone | null) => item(name, 'pole/postgresql', tone)
const connection = (from: string, to: string): GroupConnection => ({
  id: `${from}-${to}`,
  name: to,
  from,
  to,
  state: 'works',
  failureCode: null,
})
const names = (tiles: { item: GroupItem }[]) => tiles.map((tile) => tile.item.name)

it('shows a resource as ready only when its instances were seen to be ready', () => {
  expect(tileColor({ status: { label: 'Ready', tone: 'success' } })).toBe('ready')
  expect(tileColor({ status: { label: 'Deployed', tone: 'done' } })).toBe('plain')
  expect(tileColor({ status: null })).toBe('plain')
  expect(tileColor({ status: { label: 'Retrying', tone: 'warning' } })).toBe('attention')
  expect(tileColor({ status: { label: 'Failed', tone: 'danger' } })).toBe('attention')
})

it('places applications on the left, what they use on the right and the rest below', () => {
  const map = groupMap(
    [database('orders'), service('checkout'), service('alone'), database('cache')],
    [connection('checkout', 'orders')],
  )
  expect(names(map.left)).toEqual(['checkout'])
  expect(names(map.right)).toEqual(['orders'])
  expect(names(map.loose)).toEqual(['alone', 'cache'])
  expect(map.lines).toHaveLength(1)
  expect(map.shown).toBe(4)
})

it('draws a line between two applications', () => {
  const map = groupMap([service('shop'), service('billing')], [connection('shop', 'billing')])
  expect(names(map.left)).toEqual(['billing', 'shop'])
  expect(map.lines[0]).toMatchObject({
    from: { side: 'left', row: 1 },
    to: { side: 'left', row: 0 },
  })
})

it('keeps what needs attention and the most connected ones, and counts what it leaves out', () => {
  const many = Array.from({ length: mapRows + 2 }, (_, index) => service(`service-${index}`))
  const broken = service('broken', 'danger')
  const hub = service('hub')
  const items = [...many, broken, hub, database('orders'), database('files')]
  const map = groupMap(items, [
    ...many.map(({ key }) => connection(key, 'orders')),
    connection('broken', 'orders'),
    connection('hub', 'orders'),
    connection('hub', 'files'),
  ])
  expect(map.left).toHaveLength(mapRows)
  expect(names(map.left)).toEqual(expect.arrayContaining(['broken', 'hub']))
  expect(map.right.find((tile) => tile.item.name === 'orders')?.leftOut).toBe(
    items.length - 2 - mapRows,
  )
  expect(map.shown).toBe(mapRows + 2)
})

it('limits the tiles without a connection', () => {
  const map = groupMap(
    Array.from({ length: looseTiles + 3 }, (_, index) =>
      service(`service-${index}`, index === looseTiles + 2 ? 'danger' : 'success'),
    ),
    [],
  )
  expect(map.loose).toHaveLength(looseTiles)
  expect(names(map.loose)).toContain(`service-${looseTiles + 2}`)
  expect(map.rows).toBe(0)
})
