// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { cronText } from './cronText'

it.each([
  ['* * * * *', 'Every minute'],
  ['*/15 * * * *', 'Every 15 minutes'],
  ['0 * * * *', 'Every hour'],
  ['20 * * * *', 'Every hour, 20 min after the hour'],
  ['0 */6 * * *', 'Every 6 hours'],
  ['5 */6 * * *', 'Every 6 hours, 5 min after the hour'],
  ['0 3 * * *', 'Every day at 03:00'],
  ['30 6 * * 1-5', 'Monday to Friday at 06:30'],
  ['0 9 * * 7', 'Every Sunday at 09:00'],
  ['0 9 13 * *', 'Every month on day 13 at 09:00'],
])('says %s in words', (schedule, words) => {
  expect(cronText(schedule)).toBe(words)
})

// The pauses are not equal, or the rule needs more words than the expression itself.
it.each([
  '*/7 * * * *',
  '0 */5 * * *',
  '0 9 13 * 1',
  '0 9 * 1 *',
  '0,30 9 * * *',
  '0 3 * *',
  '0 25 * * *',
  '0 9 32 * *',
])('leaves %s without words instead of a wrong sentence', (schedule) => {
  expect(cronText(schedule)).toBeUndefined()
})
