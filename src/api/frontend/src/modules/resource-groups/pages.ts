// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const groupType = 'pole/resource-group'
/** The list, as breadcrumbs and links name it. */
export const groupList = 'Resource groups'
export const groupSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'resources', label: 'Resources' },
  { id: 'isolation', label: 'Isolation' },
  { id: 'configuration', label: 'Configuration' },
  { id: 'activity', label: 'Activity' },
] as const
