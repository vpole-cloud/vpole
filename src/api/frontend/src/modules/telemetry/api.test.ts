// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { afterEach, expect, it, vi } from 'vitest'
import { telemetryApi } from './api'
import type { TelemetryDestinationSettings } from './types'

afterEach(() => vi.unstubAllGlobals())

const settings: TelemetryDestinationSettings = {
  kind: 'External',
  endpoint: 'https://otlp.example.net',
  protocol: 'Grpc',
  headers: [],
  tls: { mode: 'SystemTrust' },
}
const read = { id: 'one', revision: 4 }

it('changes and deletes the revision that the reader saw, in the active tenant', async () => {
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(new Response('{"id":"one"}'))
    .mockResolvedValueOnce(new Response(null, { status: 204 }))
  vi.stubGlobal('fetch', fetch)
  const client = telemetryApi('https://api.test', () => 'token', 'tenant')
  const { signal } = new AbortController()

  await client.update(read, settings, signal)
  await client.remove(read, signal)

  const [update, remove] = fetch.mock.calls
  expect(update[0]).toBe('https://api.test/api/v1/telemetry/destinations/one')
  expect(JSON.parse(update[1].body)).toEqual({ expectedRevision: 4, settings })
  expect(remove[0]).toBe('https://api.test/api/v1/telemetry/destinations/one?expectedRevision=4')
  for (const [, request] of fetch.mock.calls)
    expect(request.headers).toMatchObject({
      Authorization: 'Bearer token',
      'X-Pole-Tenant-ID': 'tenant',
    })
})

it('keeps the code of a refusal, so a dialog can say that the destination is in use', async () => {
  vi.stubGlobal(
    'fetch',
    vi
      .fn()
      .mockResolvedValue(new Response('{"code":"telemetry.destination-in-use"}', { status: 409 })),
  )
  await expect(
    telemetryApi('https://api.test', () => 'token', 'tenant').remove(
      read,
      new AbortController().signal,
    ),
  ).rejects.toMatchObject({ status: 409, code: 'telemetry.destination-in-use' })
})
