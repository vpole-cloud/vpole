// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from 'vitest'
import { uiTestMarkers } from '../../scripts/assertProductionBundle.mjs'
import { uiTestAuthMarker } from './uiTestKeycloak'

test('the production bundle check looks for the markers the ui-test modules carry', () => {
  expect(uiTestMarkers).toContain(uiTestAuthMarker)
  // The global through which UI tests drive the fake hub in uiTestRealtime.ts.
  expect(uiTestMarkers).toContain('__POLE_UI_TEST_REALTIME__')
})
