// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { fieldRefusal } from '../../data/fieldRefusal'
import type { Connection, ConnectionProblems } from './connection'

const has = (error: unknown, code: string) => error instanceof ApiError && error.code === code

/** Why the server refused a part of the settings. */
export function refusedConnection(
  error: unknown,
  { headers, authority }: Pick<Connection, 'headers' | 'authority'>,
): ConnectionProblems {
  // The server does not say which secret it was.
  const unavailable = has(error, 'telemetry.destination-secret-unavailable')
    ? 'A selected secret or key is not available any more. Select another one.'
    : ''
  return {
    endpoint: fieldRefusal(error, 'Settings.external.Endpoint'),
    headers: (headers.length && unavailable) || fieldRefusal(error, 'Settings.external.Headers'),
    authority: (authority && unavailable) || fieldRefusal(error, 'Settings.external.tls'),
  }
}
export const isNameTaken = (error: unknown) => has(error, 'telemetry.destination-name-exists')
/** Somebody saved the destination after this page read it. */
export const isOutdated = (error: unknown) => has(error, 'telemetry.destination-revision-conflict')
