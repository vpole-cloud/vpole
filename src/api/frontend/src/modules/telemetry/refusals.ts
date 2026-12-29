// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { fieldRefusal } from '../../data/fieldRefusal'
import type { ConnectionProblems } from './connection'

const has = (error: unknown, code: string) => error instanceof ApiError && error.code === code

/** Why the server refused a part of the settings. */
export const refusedConnection = (error: unknown): ConnectionProblems => ({
  endpoint: fieldRefusal(error, 'Settings.external.Endpoint'),
  headers: has(error, 'telemetry.destination-secret-unavailable')
    ? 'A selected secret or key is not available any more. Select another one.'
    : fieldRefusal(error, 'Settings.external.Headers'),
  authority: fieldRefusal(error, 'Settings.external.tls'),
})
export const isNameTaken = (error: unknown) => has(error, 'telemetry.destination-name-exists')
/** Somebody saved the destination after this page read it. */
export const isOutdated = (error: unknown) => has(error, 'telemetry.destination-revision-conflict')
