// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { lastPlannedTime, nextPlannedTime } from './cronSchedule'

const last = (schedule: string, now: string) => {
  const time = lastPlannedTime(schedule, Date.parse(now))
  return time === undefined ? undefined : new Date(time).toISOString().slice(0, 16)
}

it.each([
  ['0 3 * * *', '2026-07-18T03:00:00Z', '2026-07-18T03:00'],
  ['0 3 * * *', '2026-07-18T02:59:59Z', '2026-07-17T03:00'],
  ['*/15 * * * *', '2026-07-18T10:14:59Z', '2026-07-18T10:00'],
  ['10,40 8-14/3 * 1,7 1-5', '2026-07-18T09:00:00Z', '2026-07-17T14:40'],
  // A single value with a step runs to the end of the field, as on the server.
  ['5/20 1 * * *', '2026-07-18T01:44:00Z', '2026-07-18T01:25'],
  // Two restricted day fields mean either of them: Monday 13 July and Monday 20 July.
  ['0 9 13 * 1', '2026-07-19T00:00:00Z', '2026-07-13T09:00'],
  ['0 9 14 * 1', '2026-07-19T00:00:00Z', '2026-07-14T09:00'],
  ['0 9 * * 7', '2026-07-18T00:00:00Z', '2026-07-12T09:00'],
  ['0 9 13 * *', '2026-07-12T00:00:00Z', '2026-06-13T09:00'],
  ['0 0 29 2 *', '2026-07-18T00:00:00Z', '2024-02-29T00:00'],
])('finds the last planned time of %s before %s', (schedule, now, expected) => {
  expect(last(schedule, now)).toBe(expected)
})

it.each(['', '0 3 * *', '0 3 * * * *', '60 * * * *', '20-10 * * * *', '1,,2 * * * *', '0 3 L * *'])(
  'says nothing about the invalid schedule "%s"',
  (schedule) => {
    expect(last(schedule, '2026-07-18T00:00:00Z')).toBeUndefined()
  },
)

it('says nothing about a date that does not exist', () => {
  expect(last('0 0 31 2 *', '2026-07-18T00:00:00Z')).toBeUndefined()
})

it.each([
  ['0 3 * * *', '2026-07-18T03:00:00Z', '2026-07-19T03:00'],
  ['0 3 * * *', '2026-07-18T02:59:59Z', '2026-07-18T03:00'],
  ['*/15 * * * *', '2026-07-18T23:50:00Z', '2026-07-19T00:00'],
  // Either the 21st or a Monday, which is the 20th.
  ['0 9 21 * 1', '2026-07-19T00:00:00Z', '2026-07-20T09:00'],
  ['0 9 * * 7', '2026-07-18T00:00:00Z', '2026-07-19T09:00'],
  ['0 0 29 2 *', '2026-07-18T00:00:00Z', '2028-02-29T00:00'],
])('finds the next planned time of %s after %s', (schedule, now, expected) => {
  const time = nextPlannedTime(schedule, Date.parse(now))
  expect(new Date(time!).toISOString().slice(0, 16)).toBe(expected)
})

it.each(['0 0 31 2 *', '60 * * * *', ''])('names no next time for "%s"', (schedule) => {
  expect(nextPlannedTime(schedule, Date.parse('2026-07-18T00:00:00Z'))).toBeUndefined()
})
