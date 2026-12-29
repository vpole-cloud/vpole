// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/**
 * The server's `PostgresName`, `RedisName`, `SeaweedFSName`, `ResourceConnectionName` and `BackupName` rule for a resource that
 * other resources and Git refer to by name.
 */
export const resourceNameMaximumLength = 30
/** Also an input `pattern`, where browsers require the escaped hyphen. */
export const resourceNamePattern = '[a-z]([a-z0-9\\-]*[a-z0-9])?'
export const resourceNameRule =
  'Up to 30 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.'
const resourceName = new RegExp(`^${resourceNamePattern}$`)
export const isResourceName = (value: string) =>
  value.length <= resourceNameMaximumLength && resourceName.test(value)

/**
 * A valid name for what joins two resources. Two long names share the room, and the end tells apart what is cut to
 * the same.
 */
export function pairName(first: string, second: string, fallback: string) {
  const full = asName(`${first}-${second}`)
  const name =
    full.length <= resourceNameMaximumLength
      ? full
      : [asName(first.slice(0, 12)), asName(second.slice(0, 12)), shortHash(full)].join('-')
  const valid = name.replace(/^[^a-z]+/, '')
  return isResourceName(valid) ? valid : fallback
}
const asName = (text: string) =>
  text
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
/** Four characters that depend only on the text. */
const shortHash = (text: string) => {
  let hash = 0
  for (const character of text) hash = (hash * 31 + character.charCodeAt(0)) % 36 ** 4
  return hash.toString(36).padStart(4, '0')
}
