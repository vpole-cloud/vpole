// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/**
 * The server's `RedisName`, `SeaweedFSName`, `ResourceConnectionName` and `BackupName` rule for a resource that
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
