// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ListKind } from '../../ui/listState'

export const computeProfiles = 'compute-profiles'
/** One page without links between sections; the registration needs its name. */
export const computeProfileSections = [{ id: 'details', label: 'Details' }] as const

/** The words of the list. */
export const computeProfileList = {
  one: 'compute profile',
  many: 'compute profiles',
  purpose: 'A compute profile is a size that people choose when they create something.',
  installation: true,
  create: { label: 'New profile' },
} satisfies ListKind
