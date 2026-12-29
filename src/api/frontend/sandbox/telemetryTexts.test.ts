// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment node

import { readFileSync } from 'node:fs'
import { expect, it } from 'vitest'
import { reasonTexts, stateNames } from '../src/modules/telemetry/texts'

const { schemas } = JSON.parse(
  readFileSync(new URL('../ui-tests/openapi.json', import.meta.url), 'utf8'),
).components as { schemas: Record<string, { enum: (string | null)[] }> }
const valuesOf = (schema: string) => schemas[schema].enum.filter((value) => value !== null).sort()

// Here and not in the module, because the console may not read the files of the UI tests.
it('has words for every delivery state and reason of the server, and for no other', () => {
  expect(Object.keys(reasonTexts).sort()).toEqual(valuesOf('TelemetryDeliveryReason'))
  expect(Object.keys(stateNames).sort()).toEqual(valuesOf('TelemetryDeliveryStateKind'))
})
