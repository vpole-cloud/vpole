// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { parseTags } from '../../data/tags'
import type { RedisService } from './types'

/** What can change after creation. */
export interface Settings {
  /** The profile that the service uses now, or another one. */
  computeProfileId: string
  /** As typed, separated by commas. */
  tags: string
}
export type SettingName = keyof Settings

/**
 * Only what the reader changed, with what the server had when the edit began. Everything else follows the
 * server while the draft is open.
 */
export type ConfigurationDraft = Partial<Record<SettingName, { from: string; to: string }>>

export const emptyDraft: ConfigurationDraft = {}

export const savedSettings = ({ placement, tags }: RedisService): Settings => ({
  computeProfileId: placement?.compute.profile.computeProfileId ?? '',
  tags: tags.join(', '),
})

/** Tags have no order, so another order is no change. */
const signature = (name: SettingName, value: string) =>
  name === 'tags' ? JSON.stringify(parseTags(value).sort()) : value
const same = (name: SettingName, left: string, right: string) =>
  signature(name, left) === signature(name, right)

/** The changes without those that the server has already, by a save or by somebody else. */
export function withoutSettled(redis: RedisService, draft: ConfigurationDraft): ConfigurationDraft {
  const saved = savedSettings(redis)
  return Object.fromEntries(
    Object.entries(draft).filter(
      ([name, edit]) => !same(name as SettingName, edit.to, saved[name as SettingName]),
    ),
  )
}

/**
 * The draft after somebody saved a new version. A value that the reader typed and took back is no edit, so it
 * follows the server. After a change by somebody else the same value is a choice between two, and stays.
 */
export function draftForNewVersion(
  redis: RedisService,
  draft: ConfigurationDraft,
  before: Settings,
): ConfigurationDraft {
  const edits = Object.entries(draft).filter(([key, { from, to }]) => {
    const name = key as SettingName
    return !same(name, from, to) || !same(name, from, before[name])
  })
  return withoutSettled(redis, Object.fromEntries(edits))
}

export function changeSetting(
  redis: RedisService,
  draft: ConfigurationDraft,
  name: SettingName,
  to: string,
): ConfigurationDraft {
  const from = draft[name]?.from ?? savedSettings(redis)[name]
  return { ...draft, [name]: { from, to } }
}

/** What the reader and somebody else both changed, to different values. */
export function conflictsOf(redis: RedisService, draft: ConfigurationDraft): SettingName[] {
  const saved = savedSettings(redis)
  return (Object.keys(withoutSettled(redis, draft)) as SettingName[]).filter(
    (name) => !same(name, draft[name]!.from, saved[name]),
  )
}

export function resolveConflict(
  redis: RedisService,
  draft: ConfigurationDraft,
  name: SettingName,
  keep: 'mine' | 'server',
): ConfigurationDraft {
  const { [name]: edit, ...others } = draft
  return keep === 'server' || !edit
    ? others
    : { ...others, [name]: { from: savedSettings(redis)[name], to: edit.to } }
}
