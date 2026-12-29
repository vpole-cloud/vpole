// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import {
  changeSetting,
  conflictsOf,
  draftForNewVersion,
  resolveConflict,
  withoutSettled,
  type SavedSettings,
} from './settingsDraft'

/** The items of a list, such as variables, are settings that may be missing. */
describe('settings that the server does not have', () => {
  const none: SavedSettings<string> = {}
  const one: SavedSettings<string> = { a: '1' }

  it('counts a new item as a change until it is empty again', () => {
    const added = changeSetting(none, {}, 'a', '1')
    expect(added).toEqual({ a: { from: '', to: '1' } })
    expect(withoutSettled(none, added)).toEqual(added)
    expect(withoutSettled(none, changeSetting(none, added, 'a', ''))).toEqual({})
  })

  it('has nothing left to save when somebody added or removed the same item', () => {
    expect(draftForNewVersion(one, changeSetting(none, {}, 'a', '1'), none)).toEqual({})
    expect(draftForNewVersion(none, changeSetting(one, {}, 'a', ''), one)).toEqual({})
  })

  it('asks when somebody removed an item that the reader changed', () => {
    const draft = draftForNewVersion(none, changeSetting(one, {}, 'a', '2'), one)
    expect(conflictsOf(none, draft)).toEqual(['a'])
    expect(resolveConflict(none, draft, 'a', 'server')).toEqual({})
    const mine = resolveConflict(none, draft, 'a', 'mine')
    expect(mine).toEqual({ a: { from: '', to: '2' } })
    expect(conflictsOf(none, mine)).toEqual([])
  })
})
