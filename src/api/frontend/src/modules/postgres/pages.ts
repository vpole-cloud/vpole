// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const postgresType = 'pole/postgresql'
/** The list, as breadcrumbs and links name it. */
export const postgresList = 'PostgreSQL databases'
export const postgresSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'configuration', label: 'Configuration' },
  { id: 'credentials', label: 'Credentials' },
  { id: 'operations', label: 'Operations' },
  { id: 'activity', label: 'Activity' },
] as const
