// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const redisSections = ['overview', 'operations', 'configuration', 'activity'] as const
export type RedisSection = (typeof redisSections)[number]
export const redisType = 'pole/redis'
export const redisNameMaximumLength = 30
/** The server's `RedisName` rule, also used as an input `pattern`, where browsers require the escaped hyphen. */
export const redisNamePattern = '[a-z]([a-z0-9\\-]*[a-z0-9])?'
export const redisNameRule =
  'Up to 30 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.'
const redisName = new RegExp(`^${redisNamePattern}$`)
export const isRedisName = (value: string) =>
  value.length <= redisNameMaximumLength && redisName.test(value)
export const parseRedisTags = (value: string) => [
  ...new Set(
    value
      .split(',')
      .map((tag) => tag.trim())
      .filter(Boolean),
  ),
]
