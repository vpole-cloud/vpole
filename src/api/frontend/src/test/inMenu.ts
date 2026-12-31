// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppView } from '../shell/contracts'

/** A place in the menu for the views of a test that is not about the menu. */
export const inMenu: AppView['navigation'] = { group: 'General', icon: () => null }
/** The same for a view of the administration area. */
export const inAdministrationMenu: AppView['navigation'] = {
  group: 'Infrastructure',
  icon: () => null,
}
