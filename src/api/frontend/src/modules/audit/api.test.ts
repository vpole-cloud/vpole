// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { afterEach, expect, it, vi } from 'vitest'
import { jsonResponse } from '../../test/http'
import { auditApi } from './api'

afterEach(() => vi.unstubAllGlobals())

const stubFetch = () => {
  const fetchMock = vi.fn(() => jsonResponse({ items: [], nextCursor: null }))
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}
const tenantHeader = (fetchMock: ReturnType<typeof stubFetch>) =>
  new Headers((fetchMock.mock.calls.at(-1) as unknown as [string, RequestInit])[1].headers).get(
    'X-Pole-Tenant-ID',
  )

it('reads the platform history without a tenant header, even from a tenant-bound client', async () => {
  const fetchMock = stubFetch()
  const client = auditApi('http://localhost', () => 'token', 'tenant-a')

  await client.platform({}, undefined, new AbortController().signal)
  expect(tenantHeader(fetchMock)).toBeNull()

  await client.tenant({}, undefined, new AbortController().signal)
  expect(tenantHeader(fetchMock)).toBe('tenant-a')
})
