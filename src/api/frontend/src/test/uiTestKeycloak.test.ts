// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from 'vitest'
import { uiTestAuthMarker as checkedMarker } from '../../scripts/assertProductionBundle.mjs'
import { uiTestAuthMarker } from './uiTestKeycloak'

test('the production bundle check looks for the marker the ui-test sign-in carries', () => {
  expect(checkedMarker).toBe(uiTestAuthMarker)
})
