// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import * as api from '../../api'
import { useWebServiceEligibility } from './useWebServiceEligibility'
import { createRealtimeConnection } from '../../realtime/connection'
import { RealtimeProvider } from '../../realtime/RealtimeProvider'
import { createRealtimeSession } from '../../realtime/sessionApi'
import { FakeConnection } from '../../test/fakeRealtimeConnection'
import { openCluster, pausedCluster } from '../../test/cluster'
import { deferred } from '../../test/http'
import { createTestApp } from '../../test/TestApp'
import type { AvailableComputeProfile, AvailableStorageProfile } from '../../types'
import { useResourceChoices } from '../../data/useResourceChoices'
import { AppContext } from '../../shell/AppContext'
import { gitOpsTestServices } from '../gitops/testServices'
import { postgresPermissions } from '../postgres/permissions'

vi.mock('../../api', () => ({
  fetchAvailableComputeProfiles: vi.fn(),
  fetchCluster: vi.fn(),
  fetchAvailableStorageProfiles: vi.fn(),
  fetchIsolationScopes: vi.fn(),
  fetchResourceGroups: vi.fn(),
}))
vi.mock('../../realtime/connection', () => ({ createRealtimeConnection: vi.fn() }))
vi.mock('../../realtime/sessionApi', () => ({
  createRealtimeSession: vi.fn(),
  revokeRealtimeSession: vi.fn(async () => {}),
}))
const profile: AvailableComputeProfile = {
  id: 'small',
  technicalName: 'small',
  displayName: 'Before profile',
  description: '',
  resources: {
    requests: { cpuMillis: 100, memoryMi: 128 },
    limits: { cpuMillis: 200, memoryMi: 256 },
  },
  architecture: 'Amd64',
  extendedResources: [],
  isDefault: true,
  revision: 1,
}
const disk: AvailableStorageProfile = {
  technicalName: 'test-disk',
  id: 'disk',
  displayName: 'Disk',
  description: '',
  mediaType: 'SSD',
  performanceTier: 'Standard',
  isDefault: true,
  revision: 1,
  allowedResourceTypes: ['pole/postgresql'],
}
let root: Root
let connection: FakeConnection
let ws!: ReturnType<typeof useWebServiceEligibility>
let choices!: ReturnType<typeof useResourceChoices>
let hidden = false
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  vi.useFakeTimers()
  vi.clearAllMocks()
  hidden = false
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden })
  window.dispatchEvent(new Event('pageshow'))
  root = createTestApp().root
  connection = new FakeConnection()
  vi.mocked(createRealtimeConnection).mockReturnValue(connection)
  vi.mocked(createRealtimeSession).mockResolvedValue({
    expiresAtUtc: new Date(Date.now() + 300000).toISOString(),
  })
  vi.mocked(api.fetchCluster).mockResolvedValue(openCluster)
  vi.mocked(api.fetchAvailableComputeProfiles).mockResolvedValue([profile])
  vi.mocked(api.fetchAvailableStorageProfiles).mockResolvedValue([disk])
  vi.mocked(api.fetchResourceGroups).mockResolvedValue({
    items: [{ id: 'group', name: 'Group', description: '', tags: [], resourceCount: 0 }],
    pageNumber: 1,
    pageSize: 200,
    totalCount: 1,
  })
  vi.mocked(api.fetchIsolationScopes).mockResolvedValue([
    {
      id: 'scope',
      resourceGroupId: 'group',
      name: 'Scope',
      lifecycle: 'active',
      isDefault: true,
      revision: 1,
      createdAtUtc: '',
      updatedAtUtc: '',
    },
  ])
})
afterEach(async () => {
  await act(async () => root.unmount())
  window.dispatchEvent(new Event('pageshow'))
  vi.useRealTimers()
})
function WsProbe({ active = true }: { active?: boolean }) {
  const value = useWebServiceEligibility(
    { baseUrl: 'api', tenantId: 'tenant', token: 'current' },
    active,
    'group',
  )
  useLayoutEffect(() => {
    ws = value
  }, [value])
  return null
}
function ChoicesProbe({ active = true }: { active?: boolean }) {
  const value = useResourceChoices(
    { baseUrl: 'api', tenantId: 'tenant', token: 'current' },
    'pole/postgresql',
    postgresPermissions.write,
    {
      groupId: 'group',
      isolationScopeId: 'scope',
      computeProfileId: 'small',
      storageProfileId: 'disk',
    },
    active,
  )
  useLayoutEffect(() => {
    choices = value
  }, [value])
  return null
}
const renderWs = (active = true) =>
  root.render(
    <RealtimeProvider baseUrl="api" token="current" enabled>
      <WsProbe active={active} />
    </RealtimeProvider>,
  )
const renderChoices = () => {
  const services = gitOpsTestServices({
    api: { baseUrl: 'api', tenantId: 'tenant', token: 'current' },
  })
  return act(async () =>
    root.render(
      <RealtimeProvider baseUrl="api" token="current" enabled>
        <AppContext.Provider value={services}>
          <ChoicesProbe />
        </AppContext.Provider>
      </RealtimeProvider>,
    ),
  )
}
const hint = (topic: 'workspace-inventory' | 'resource-groups' | 'deployment-target-eligibility') =>
  connection.changed({
    version: 1,
    topic,
    tenantId: 'tenant',
    ...(topic === 'deployment-target-eligibility' ? {} : { resourceGroupId: 'group' }),
    ...(topic === 'resource-groups' ? { resourceId: 'group' } : {}),
  })

it('updates web-service profiles on hints and releases them while hidden', async () => {
  await act(async () => renderWs())
  await act(async () => vi.advanceTimersByTimeAsync(500))
  expect(ws).toMatchObject({ items: [profile], status: 'success' })
  expect(api.fetchAvailableComputeProfiles).toHaveBeenLastCalledWith(
    'api',
    'pole/web-service',
    'current',
    'tenant',
    expect.any(AbortSignal),
  )
  vi.mocked(api.fetchAvailableComputeProfiles).mockResolvedValue([{ ...profile, revision: 2 }])
  await act(async () => hint('workspace-inventory'))
  await act(async () => vi.advanceTimersByTimeAsync(250))
  expect(ws.items[0].revision).toBe(2)
  await act(async () => renderWs(false))
  vi.mocked(api.fetchAvailableComputeProfiles).mockClear()
  await act(async () => hint('workspace-inventory'))
  await act(async () => vi.advanceTimersByTimeAsync(60000))
  expect(api.fetchAvailableComputeProfiles).not.toHaveBeenCalled()
  await act(async () => renderWs())
  await act(async () => vi.advanceTimersByTimeAsync(500))
  expect(api.fetchAvailableComputeProfiles).toHaveBeenCalled()
})

it('keeps a slow profile GET alive and applies one authoritative trailing profile read after a burst', async () => {
  const old = deferred<AvailableComputeProfile[]>()
  let signal!: AbortSignal
  vi.mocked(api.fetchAvailableComputeProfiles).mockImplementationOnce(
    (_base, _type, _token, _tenant, value) => {
      signal = value!
      return old.promise
    },
  )
  vi.mocked(api.fetchAvailableComputeProfiles).mockResolvedValue([{ ...profile, revision: 2 }])
  await act(async () => renderWs())
  await act(async () => {
    for (let index = 0; index < 10; index++) hint('workspace-inventory')
    await vi.advanceTimersByTimeAsync(250)
  })
  expect(signal.aborted).toBe(false)
  expect(api.fetchAvailableComputeProfiles).toHaveBeenCalledTimes(1)
  await act(async () => old.resolve([profile]))
  await act(async () => vi.advanceTimersByTimeAsync(1000))
  expect(api.fetchAvailableComputeProfiles).toHaveBeenCalledTimes(2)
  expect(ws.items[0].revision).toBe(2)
})

it('keeps web-service profiles usable during their refresh and rejects them after it fails', async () => {
  await act(async () => renderWs())
  await act(async () => vi.advanceTimersByTimeAsync(500))
  const profiles = deferred<AvailableComputeProfile[]>()
  vi.mocked(api.fetchAvailableComputeProfiles).mockClear()
  vi.mocked(api.fetchAvailableComputeProfiles).mockReturnValue(profiles.promise)
  await act(async () => hint('workspace-inventory'))
  await act(async () => vi.advanceTimersByTimeAsync(250))
  expect(api.fetchAvailableComputeProfiles).toHaveBeenCalled()
  expect(ws.status).toBe('success')
  await act(async () => {
    profiles.reject(new Error('Unavailable'))
    await vi.advanceTimersByTimeAsync(0)
  })
  expect(ws.status).toBe('error')
})

it('refreshes provisioning choices and rejects a removed profile without replacing the selection', async () => {
  await renderChoices()
  await act(async () => vi.advanceTimersByTimeAsync(500))
  expect(choices.allowed).toBe(true)
  for (const read of [api.fetchAvailableStorageProfiles, api.fetchAvailableComputeProfiles])
    expect(read).toHaveBeenLastCalledWith(
      'api',
      'pole/postgresql',
      'current',
      'tenant',
      expect.any(AbortSignal),
    )
  vi.mocked(api.fetchAvailableStorageProfiles).mockResolvedValue([{ ...disk, id: 'other' }])
  await act(async () => hint('resource-groups'))
  await act(async () => vi.advanceTimersByTimeAsync(250))
  expect(choices.allowed).toBe(false)
  expect(choices.storageProfile).toBe('disk')
  expect(choices.requirements.storage).toEqual({ kind: 'gone' })
  await act(async () => {
    hidden = true
    document.dispatchEvent(new Event('visibilitychange'))
  })
  vi.mocked(api.fetchAvailableStorageProfiles).mockClear()
  await act(async () => vi.advanceTimersByTimeAsync(120000))
  expect(api.fetchAvailableStorageProfiles).not.toHaveBeenCalled()
})

it('stops provisioning on a pause and still offers the profiles', async () => {
  await renderChoices()
  await act(async () => vi.advanceTimersByTimeAsync(500))
  vi.mocked(api.fetchCluster).mockResolvedValue(pausedCluster)
  await act(async () => hint('deployment-target-eligibility'))
  await act(async () => vi.advanceTimersByTimeAsync(250))
  expect(choices.cluster.paused).toBe(true)
  expect(choices.allowed).toBe(false)
  expect(choices.blocked).toBe(false)
})

it('keeps provisioning allowed during a refresh of its choices and stops it after the refresh fails', async () => {
  await renderChoices()
  await act(async () => vi.advanceTimersByTimeAsync(500))
  expect(choices.allowed).toBe(true)
  const disks = deferred<AvailableStorageProfile[]>()
  vi.mocked(api.fetchAvailableStorageProfiles).mockClear()
  vi.mocked(api.fetchAvailableStorageProfiles).mockReturnValue(disks.promise)
  await act(async () => hint('resource-groups'))
  await act(async () => vi.advanceTimersByTimeAsync(250))
  expect(api.fetchAvailableStorageProfiles).toHaveBeenCalled()
  expect(choices.allowed).toBe(true)
  await act(async () => {
    disks.reject(new Error('Unavailable'))
    await vi.advanceTimersByTimeAsync(0)
  })
  expect(choices.allowed).toBe(false)
})
