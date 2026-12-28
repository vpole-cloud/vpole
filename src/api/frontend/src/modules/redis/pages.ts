// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const redisType = 'pole/redis'
/** The list, as breadcrumbs and links name it. */
export const redisList = 'Redis services'
export const redisSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'configuration', label: 'Configuration' },
  { id: 'operations', label: 'Operations' },
  { id: 'activity', label: 'Activity' },
] as const
