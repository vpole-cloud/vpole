// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { appRegistry } from '../index'
import { typesWithActivity } from './links'

it('knows every registered type whose page has the section Activity', () => {
  const { resourceTypes, views } = appRegistry
  const withActivity = resourceTypes.filter(({ viewId }) =>
    views
      .find((view) => view.id === viewId)
      ?.pages?.resource?.sections?.some(({ id }) => id === 'activity'),
  )
  expect(withActivity.length).toBeGreaterThan(0)
  // Domain zones have such a page, but are not a registered type.
  expect([...typesWithActivity].sort()).toEqual(
    [...withActivity.map(({ id }) => id), 'pole/domain-zone'].sort(),
  )
})
