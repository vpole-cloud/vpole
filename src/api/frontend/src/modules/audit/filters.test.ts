// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { activityQuery, apiFilter, readActivity, validDays } from './filters'

const types = ['pole/postgresql']

it.each([
  'who=user%3Au-ada&resource=pole%2Fpostgresql&when=7d&after=c1&after=c2',
  'who=credential',
  'who=automation%3Asource-1&from=2026-12-01&to=2026-12-02',
  '',
])('keeps the address %s', (address) => {
  expect(activityQuery(readActivity(address, types)).toString()).toBe(address)
})

it.each([
  'who=robot:1',
  'who=user',
  'who=constructor',
  'resource=pole/unknown',
  'when=9d',
  'when=toString',
  'from=2026-02-31',
  'from=yesterday',
  'from=2026-12-03&to=2026-12-02',
])('reads %s as no filter', (address) => {
  const read = readActivity(address, types)
  expect(activityQuery(read).toString()).toBe('')
})

it('includes both chosen days, in the time zone of the reader', () => {
  const filter = apiFilter({ when: { from: '2026-12-01', to: '2026-12-02' } }, 0)
  expect(filter.from).toBe(new Date(2026, 11, 1).toISOString())
  expect(filter.to).toBe(new Date(2026, 11, 3).toISOString())
})

it('starts a period before the time when it was chosen, whatever the clock says now', () => {
  const chosen = Date.parse('2026-12-20T10:00:00Z')
  expect(apiFilter({ when: { period: '7d' } }, chosen)).toMatchObject({
    from: '2026-12-13T10:00:00.000Z',
    to: undefined,
  })
})

it('needs at least one day, and the first one not after the last', () => {
  expect(validDays({})).toBe(false)
  expect(validDays({ from: '2026-12-01' })).toBe(true)
  expect(validDays({ from: '2026-12-02', to: '2026-12-02' })).toBe(true)
  expect(validDays({ from: '2026-12-02', to: '2026-12-01' })).toBe(false)
})
