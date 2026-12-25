// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const secretType = 'pole/secret'
/** The list, as breadcrumbs and links name it. */
export const secretList = 'Secrets'
export const secretSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'values', label: 'Values' },
  { id: 'used-by', label: 'Used by' },
  { id: 'activity', label: 'Activity' },
] as const
