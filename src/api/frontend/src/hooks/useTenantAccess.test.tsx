// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { ApiError, fetchTenantAccess } from '../api'
import { createRealtimeConnection } from '../realtime/connection'
import { useRealtime } from '../realtime/context'
import type { RealtimeController } from '../realtime/controller'
import { RealtimeProvider } from '../realtime/RealtimeProvider'
import { createRealtimeSession } from '../realtime/sessionApi'
import { groupPermission, tenantPermission } from '../shell/permissions'
import { FakeConnection } from '../test/fakeRealtimeConnection'
import { deferred } from '../test/http'
import { accessFor } from '../test/permissionCatalog'
import { createTestApp } from '../test/TestApp'
import type { TenantAccess, TenantRole } from '../types'
import { useTenantAccess } from './useTenantAccess'

vi.mock('../api', async (original) => ({
  ...(await original<typeof import('../api')>()),
  fetchTenantAccess: vi.fn(),
}))
vi.mock('../realtime/connection', () => ({ createRealtimeConnection: vi.fn() }))
vi.mock('../realtime/sessionApi', () => ({
  createRealtimeSession: vi.fn(),
  revokeRealtimeSession: vi.fn(async () => {}),
}))

const membersManage = tenantPermission('pole/tenants.members.manage')
const redisWrite = groupPermission('pole/redis.write')
const credentialsRead = groupPermission('pole/postgres.credentials.read')
let root: Root
let connection: FakeConnection
let state!: ReturnType<typeof useTenantAccess>
let controller!: RealtimeController

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  vi.useFakeTimers()
  vi.clearAllMocks()
  localStorage.clear()
  root = createTestApp().root
  connection = new FakeConnection()
  vi.mocked(createRealtimeConnection).mockReturnValue(connection)
  vi.mocked(createRealtimeSession).mockResolvedValue({
    expiresAtUtc: new Date(Date.now() + 300000).toISOString(),
  })
  vi.mocked(fetchTenantAccess).mockImplementation(async (_base, tenantId) =>
    accessFor(tenantId, 'Admin'),
  )
})
afterEach(async () => {
  await act(async () => root.unmount())
  vi.useRealTimers()
})

function Probe(props: { userId: string; tenantId: string; role: TenantRole | null }) {
  const value = useTenantAccess('api', 'token', true, props.userId, props.tenantId, props.role)
  const realtime = useRealtime()
  useLayoutEffect(() => {
    state = value
    controller = realtime!
  })
  return null
}
const render = ({
  userId = 'user',
  tenantId = 'alpha',
  role = 'Admin',
}: { userId?: string; tenantId?: string; role?: TenantRole | null } = {}) =>
  act(async () =>
    root.render(
      <RealtimeProvider baseUrl="api" token="token" enabled userId={userId}>
        <Probe userId={userId} tenantId={tenantId} role={role} />
      </RealtimeProvider>,
    ),
  )
const settle = () => act(async () => vi.advanceTimersByTimeAsync(300))

it('grants nothing while the read is loading and the answered permissions afterwards', async () => {
  const pending = deferred<TenantAccess>()
  vi.mocked(fetchTenantAccess).mockImplementationOnce(() => pending.promise)
  await render()
  expect(state.can(membersManage)).toBe(false)
  expect(state.can(redisWrite)).toBe(false)
  expect(state.unknown).toBe(true)
  expect(vi.mocked(fetchTenantAccess).mock.calls[0].slice(0, 3)).toEqual(['api', 'alpha', 'token'])
  await act(async () => pending.resolve(accessFor('alpha', 'Admin')))
  expect(state.unknown).toBe(false)
  expect(state.can(membersManage)).toBe(true)
  expect(state.can(redisWrite, { resourceGroupId: 'production' })).toBe(true)
  expect(state.can(tenantPermission('pole/tenants.owners.manage'))).toBe(false)
})

it('grants nothing when the read fails or answers for another tenant', async () => {
  vi.mocked(fetchTenantAccess).mockRejectedValue(new Error('403'))
  await render()
  await settle()
  expect(state.status).toBe('error')
  expect(state.can(redisWrite)).toBe(false)
  expect(state.unknown).toBe(true)
  vi.mocked(fetchTenantAccess).mockResolvedValue(accessFor('beta', 'Owner'))
  await render({ tenantId: 'gamma' })
  await settle()
  expect(state.access).toBeNull()
  expect(state.can(redisWrite)).toBe(false)
})

it('looks a group permission up in every group and in the named group', async () => {
  vi.mocked(fetchTenantAccess).mockResolvedValue({
    ...accessFor('alpha', 'Member'),
    resourceGroups: {
      all: ['pole/redis.write'],
      groups: { production: ['pole/postgres.credentials.read'] },
    },
  })
  await render()
  await settle()
  expect(state.can(redisWrite)).toBe(true)
  expect(state.can(credentialsRead, { resourceGroupId: 'production' })).toBe(true)
  expect(state.can(credentialsRead, { resourceGroupId: 'staging' })).toBe(false)
  expect(state.can(credentialsRead)).toBe(false)
})

it('never applies the previous tenant, user or discovered role to the next one', async () => {
  await render()
  await settle()
  expect(state.can(membersManage)).toBe(true)
  const beta = deferred<TenantAccess>()
  vi.mocked(fetchTenantAccess).mockImplementationOnce(() => beta.promise)
  await render({ tenantId: 'beta' })
  expect(state.can(membersManage)).toBe(false)
  await act(async () => beta.resolve(accessFor('beta', 'Viewer')))
  expect(state.access?.tenantId).toBe('beta')
  expect(state.can(membersManage)).toBe(false)

  await render({ tenantId: 'alpha' })
  await settle()
  const other = deferred<TenantAccess>()
  vi.mocked(fetchTenantAccess).mockImplementationOnce(() => other.promise)
  await render({ userId: 'other' })
  expect(state.can(redisWrite)).toBe(false)
  await act(async () => other.resolve(accessFor('alpha', 'Member')))
  expect(state.can(redisWrite)).toBe(true)

  const demoted = deferred<TenantAccess>()
  vi.mocked(fetchTenantAccess).mockImplementationOnce(() => demoted.promise)
  await render({ userId: 'other', role: 'Viewer' })
  expect(state.can(redisWrite)).toBe(false)
  await act(async () => demoted.resolve(accessFor('alpha', 'Viewer')))
  expect(state.can(redisWrite)).toBe(false)
  expect(state.can(groupPermission('pole/redis.read'))).toBe(true)
})

it('rejects a read begun before an access change and accepts the refresh after it', async () => {
  await render()
  await settle()
  expect(state.can(membersManage)).toBe(true)
  const stale = deferred<TenantAccess>()
  vi.mocked(fetchTenantAccess)
    .mockImplementationOnce(() => stale.promise)
    .mockResolvedValue(accessFor('alpha', 'Member'))
  await act(async () => vi.advanceTimersByTimeAsync(60000))
  await act(async () =>
    connection.changed({ version: 1, topic: 'tenant-access', resourceId: 'user' }),
  )
  await act(async () => stale.resolve(accessFor('alpha', 'Owner')))
  expect(state.can(tenantPermission('pole/tenants.owners.manage'))).toBe(false)
  await settle()
  expect(state.access?.role).toBe('Member')
  expect(state.can(membersManage)).toBe(false)
  expect(state.can(redisWrite)).toBe(true)
})

it('grants nothing in a tenant whose access was revoked', async () => {
  await render()
  await settle()
  expect(state.can(redisWrite)).toBe(true)
  vi.mocked(fetchTenantAccess).mockRejectedValue(new Error('403'))
  await act(async () => connection.accessRevoked('alpha'))
  await settle()
  expect(state.can(redisWrite)).toBe(false)
})

it('keeps accepted access when a later poll fails in transport', async () => {
  await render()
  await settle()
  const granted = state.access
  vi.mocked(fetchTenantAccess).mockRejectedValue(new TypeError('Failed to fetch'))
  await act(async () => vi.advanceTimersByTimeAsync(60000))
  await settle()
  expect(state.status).toBe('error')
  expect(state.access).toBe(granted)
  expect(state.can(membersManage)).toBe(true)
})

it('drops accepted access when the API refuses a later read', async () => {
  await render()
  await settle()
  vi.mocked(fetchTenantAccess).mockRejectedValue(
    new ApiError(
      'Tenant membership required.',
      403,
      {},
      'tenant.authorization.membership-required',
    ),
  )
  await act(async () => vi.advanceTimersByTimeAsync(60000))
  await settle()
  expect(state.access).toBeNull()
  expect(state.can(redisWrite)).toBe(false)
  // The refusal is an answer, so the console explains it instead of waiting.
  expect(state.unknown).toBe(false)
})

it('keeps access through a hint during an in-flight read and accepts the read repeated after it', async () => {
  await render()
  await settle()
  const inFlight = deferred<TenantAccess>()
  vi.mocked(fetchTenantAccess)
    .mockImplementationOnce(() => inFlight.promise)
    .mockResolvedValue(accessFor('alpha', 'Member'))
  await act(async () => vi.advanceTimersByTimeAsync(60000))
  expect(state.status).toBe('loading')
  await act(async () =>
    connection.changed({ version: 1, topic: 'tenant-access', resourceId: 'user' }),
  )
  expect(state.can(membersManage)).toBe(true)
  await act(async () => inFlight.resolve(accessFor('alpha', 'Admin')))
  expect(state.can(redisWrite)).toBe(true)
  await settle()
  expect(state.status).toBe('success')
  expect(state.error).toBe('')
  expect(state.access?.role).toBe('Member')
  expect(state.can(membersManage)).toBe(false)
  expect(state.can(redisWrite)).toBe(true)
})

it('never grants a pre-revocation read again after the tenant is restored with the same role', async () => {
  await render()
  await settle()
  expect(state.can(redisWrite)).toBe(true)
  const inFlight = deferred<TenantAccess>()
  vi.mocked(fetchTenantAccess).mockImplementation(() => inFlight.promise)
  await act(async () => connection.accessRevoked('alpha'))
  expect(state.can(redisWrite)).toBe(false)
  await act(async () => {
    const epoch = controller.beginMembershipRead('api', 'user')
    controller.acceptMembershipSnapshot(
      'api',
      'user',
      epoch,
      ['alpha'],
      new AbortController().signal,
    )
  })
  await render()
  expect(controller.allowed('api', 'alpha')).toBe(true)
  expect(state.status).toBe('loading')
  expect(state.can(redisWrite)).toBe(false)
  await act(async () => inFlight.resolve(accessFor('alpha', 'Admin')))
  await settle()
  expect(state.can(redisWrite)).toBe(true)
})
