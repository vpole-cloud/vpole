// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { dayAndTime } from './dayAndTime'

const now = new Date(2026, 11, 31, 0, 30).getTime()
it.each([
  [new Date(2026, 11, 31, 0, 5), /^today at /],
  // Less than an hour ago, but another day.
  [new Date(2026, 11, 30, 23, 55), /^yesterday at /],
  [new Date(2026, 11, 29, 12, 0), /^on .*2026 at /],
])('says the day of a moment and not only its distance', (at, expected) => {
  expect(dayAndTime(at.toISOString(), now)).toMatch(expected)
})
