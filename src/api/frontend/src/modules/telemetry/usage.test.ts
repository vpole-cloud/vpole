// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { usageText } from './usage'

const names: Record<string, string> = { apps: 'Applications', data: 'Customer data' }
const usage = (
  firstGroupIds: string[],
  resources: number,
  hiddenUsers = false,
  groupDefaults = firstGroupIds.length,
) => usageText({ groupDefaults, firstGroupIds, resources, hiddenUsers }, (id) => names[id])

it.each([
  [usage([], 0), 'Nothing yet'],
  [usage([], 1), '1 service'],
  [usage(['apps'], 2), 'Default of Applications, 2 services'],
  [usage(['apps', 'data'], 0), 'Default of Applications and Customer data'],
  // The server names at most three groups, and the reader may not know the name of one.
  [usage(['apps', 'data'], 0, false, 5), 'Default of 5 groups'],
  [usage(['other'], 0), 'Default of 1 group'],
  [usage([], 1, true), '1 service, and groups that you cannot see'],
  [usage([], 0, true), null],
])('says who uses a destination: %s', (text, expected) => {
  expect(text).toBe(expected)
})
