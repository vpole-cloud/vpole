// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { parseTags } from './tags'

/** The settings of a resource that can change after creation, as its form shows them. Tags are typed with commas. */
export type SavedSettings<Name extends string> = Readonly<Record<Name, string>>

/**
 * Only what the reader changed, with what the server had when the edit began. Everything else follows the
 * server while the draft is open.
 */
export type SettingsDraft<Name extends string> = Partial<Record<Name, { from: string; to: string }>>

/** An item of a list, such as a variable, can be a setting that the server does not have; it is empty then. */
export const savedValue = <Name extends string>(saved: SavedSettings<Name>, name: Name) =>
  (saved as Partial<SavedSettings<Name>>)[name] ?? ''

const namesOf = <Name extends string>(draft: SettingsDraft<Name>) => Object.keys(draft) as Name[]
const only = <Name extends string>(
  draft: SettingsDraft<Name>,
  keep: (name: Name, edit: { from: string; to: string }) => boolean,
) =>
  Object.fromEntries(
    namesOf(draft)
      .filter((name) => keep(name, draft[name]!))
      .map((name) => [name, draft[name]]),
  ) as SettingsDraft<Name>

/** Tags have no order, so another order is no change. */
const signature = (name: string, value: string) =>
  name === 'tags' ? JSON.stringify(parseTags(value).sort()) : value
const same = (name: string, left: string, right: string) =>
  signature(name, left) === signature(name, right)

/** The changes without those that the server has already, by a save or by somebody else. */
export const withoutSettled = <Name extends string>(
  saved: SavedSettings<Name>,
  draft: SettingsDraft<Name>,
) => only(draft, (name, { to }) => !same(name, to, savedValue(saved, name)))

/**
 * The draft after somebody saved a new version. A value that the reader typed and took back is no edit, so it
 * follows the server. After a change by somebody else the same value is a choice between two, and stays.
 */
export const draftForNewVersion = <Name extends string>(
  saved: SavedSettings<Name>,
  draft: SettingsDraft<Name>,
  before: SavedSettings<Name>,
) =>
  withoutSettled(
    saved,
    only(
      draft,
      (name, { from, to }) => !same(name, from, to) || !same(name, from, savedValue(before, name)),
    ),
  )

export const changeSetting = <Name extends string>(
  saved: SavedSettings<Name>,
  draft: SettingsDraft<Name>,
  name: Name,
  to: string,
): SettingsDraft<Name> => ({
  ...draft,
  [name]: { from: draft[name]?.from ?? savedValue(saved, name), to },
})

/** What the reader and somebody else both changed, to different values. */
export const conflictsOf = <Name extends string>(
  saved: SavedSettings<Name>,
  draft: SettingsDraft<Name>,
) =>
  namesOf(withoutSettled(saved, draft)).filter(
    (name) => !same(name, draft[name]!.from, savedValue(saved, name)),
  )

export function resolveConflict<Name extends string>(
  saved: SavedSettings<Name>,
  draft: SettingsDraft<Name>,
  name: Name,
  keep: 'mine' | 'server',
): SettingsDraft<Name> {
  const others = only(draft, (other) => other !== name)
  const edit = draft[name]
  return keep === 'server' || !edit
    ? others
    : { ...others, [name]: { from: savedValue(saved, name), to: edit.to } }
}
