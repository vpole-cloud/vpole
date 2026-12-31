// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect } from 'react'
import type { Root } from 'react-dom/client'
import { createTestApp } from '../test/TestApp'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as api from '../api'
import { useTenants } from './useTenants'
import { useApiScope } from '../data/useApiScope'
import { useScopedQuery } from '../data/useScopedQuery'
import { useScopedMutation } from './useScopedMutation'
import { useStorageSettingsManager } from '../modules/platform/useStorageSettingsManager'
import { readyCluster } from '../test/platformCluster'
import type { CreateStorageProfileInput } from '../types'

const listClusters = vi.hoisted(() => vi.fn())
vi.mock('../modules/cluster/api', () => ({ clusterApi: () => ({ list: listClusters }) }))

vi.mock('../api', () => ({
  fetchTenants: vi.fn(),
  fetchDomainZones: vi.fn(),
  createDomainZone: vi.fn(),
  deleteDomainZone: vi.fn(),
  createStorageProfile: vi.fn(),
  updateStorageProfile: vi.fn(),
  fetchStorageProfiles: vi.fn(),
  fetchStorageObservation: vi.fn(),
  fetchKubernetesStorageClasses: vi.fn(),
  fetchKubernetesPersistentVolumes: vi.fn(),
  fetchKubernetesPersistentVolumeClaims: vi.fn(),
}))

// Exercise the same origin/cancellation primitives used by the domain views.
function useDomainProbe(tenantId: string) {
  const origin = useApiScope({ baseUrl: '/api', token: 'token', tenantId })
  const query = useScopedQuery({
    scope: ['/api', tenantId],
    key: ['domains', 'zones'],
    load: (signal) => api.fetchDomainZones('/api', origin.credential(), tenantId, signal),
  })
  const mutation = useScopedMutation(origin.identity)
  return {
    items: query.resource ?? [],
    status: query.status,
    submitStatus: mutation.busy ? 'loading' : 'idle',
    refresh: async () => {
      await query.refresh()
    },
    create: async (input: { label: string; technicalName: string }) => {
      await mutation.run(
        (signal) => api.createDomainZone('/api', input, origin.credential(), tenantId, signal),
        async () => {
          await query.refreshAfterWrite()
        },
      )
    },
  }
}

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>((complete) => {
    resolve = complete
  })
  return { promise, resolve }
}

let root: Root
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  vi.resetAllMocks()
  root = createTestApp().root
})
afterEach(async () => {
  await act(async () => {
    root.unmount()
  })
})

describe('loading scope changes', () => {
  it('clears tenant discovery on logout and ignores an old authenticated response', async () => {
    const oldRequest = deferred<Awaited<ReturnType<typeof api.fetchTenants>>>()
    vi.mocked(api.fetchTenants).mockReturnValue(oldRequest.promise)
    let state!: ReturnType<typeof useTenants>
    function Probe({ enabled }: { enabled: boolean }) {
      const value = useTenants('/api', 'old-token', enabled)
      useLayoutEffect(() => {
        state = value
      })
      return null
    }
    await act(async () => {
      root.render(<Probe enabled />)
    })
    expect(state.status).toBe('loading')
    await act(async () => {
      root.render(<Probe enabled={false} />)
    })
    expect(state.status).toBe('idle')
    await act(async () => {
      oldRequest.resolve([{ id: 'old', name: 'Old', isDefault: true, role: 'Owner' }])
    })
    expect(state.items).toEqual([])
    expect(state.status).toBe('idle')
    expect(localStorage.getItem('pole.activeTenantId')).toBeNull()
  })

  it('keeps the new token result when the previous discovery finishes later', async () => {
    const oldRequest = deferred<Awaited<ReturnType<typeof api.fetchTenants>>>()
    vi.mocked(api.fetchTenants).mockImplementation((_url, token) =>
      token === 'old'
        ? oldRequest.promise
        : Promise.resolve([{ id: 'new', name: 'New', isDefault: true, role: 'Owner' }]),
    )
    let state!: ReturnType<typeof useTenants>
    function Probe({ token }: { token: string }) {
      const value = useTenants('/api', token, true)
      useLayoutEffect(() => {
        state = value
      })
      return null
    }
    await act(async () => {
      root.render(<Probe token="old" />)
    })
    await act(async () => {
      root.render(<Probe token="new" />)
    })
    await act(async () => {
      oldRequest.resolve([{ id: 'old', name: 'Old', isDefault: true, role: 'Owner' }])
    })
    expect(state.activeTenantId).toBe('new')
    expect(state.items.map((tenant) => tenant.id)).toEqual(['new'])
    expect(localStorage.getItem('pole.activeTenantId')).toBe('new')
  })

  it('aborts an old tenant domain-zone refresh when the tenant changes', async () => {
    const oldRequest = deferred<Awaited<ReturnType<typeof api.fetchDomainZones>>>()
    vi.mocked(api.fetchDomainZones).mockResolvedValue([])
    let state!: ReturnType<typeof useDomainProbe>
    function Probe({ tenantId }: { tenantId: string }) {
      const value = useDomainProbe(tenantId)
      useLayoutEffect(() => {
        state = value
      })
      return null
    }
    await act(async () => {
      root.render(<Probe tenantId="old" />)
    })
    vi.mocked(api.fetchDomainZones).mockReturnValueOnce(oldRequest.promise)
    let refresh!: Promise<void>
    await act(async () => {
      refresh = state.refresh()
    })
    expect(state.status).toBe('loading')
    const oldSignal = vi.mocked(api.fetchDomainZones).mock.calls.at(-1)?.[3]
    await act(async () => {
      root.render(<Probe tenantId="new" />)
    })
    expect(oldSignal?.aborted).toBe(true)
    await act(async () => {
      oldRequest.resolve([])
      await refresh
    })
    expect(state.status).toBe('success')
    expect(state.items).toEqual([])
    expect(api.fetchDomainZones).toHaveBeenLastCalledWith(
      '/api',
      'token',
      'new',
      expect.any(AbortSignal),
    )
  })
})

it('does not append a completed zone mutation to a different tenant', async () => {
  const mutation = deferred<Awaited<ReturnType<typeof api.createDomainZone>>>()
  vi.mocked(api.createDomainZone).mockReturnValue(mutation.promise)
  vi.mocked(api.fetchDomainZones).mockResolvedValue([])
  let state!: ReturnType<typeof useDomainProbe>
  function Probe({ tenantId }: { tenantId: string }) {
    const value = useDomainProbe(tenantId)
    useLayoutEffect(() => {
      state = value
    })
    return null
  }
  await act(async () => {
    root.render(<Probe tenantId="old" />)
  })
  let create!: Promise<void>
  await act(async () => {
    create = state.create({ label: 'old', technicalName: 'old-zone' })
  })
  await act(async () => {
    root.render(<Probe tenantId="new" />)
  })
  await act(async () => {
    mutation.resolve({
      id: 'zone',
      tenantId: 'old',
      label: 'old',
      domain: 'old.test',
      technicalName: null,
      kind: 'generated',
      revision: 1,
      createdAtUtc: '',
      updatedAtUtc: '',
    })
    await create
  })
  expect(state.items).toEqual([])
  expect(state.submitStatus).toBe('idle')
})

it.each(['create', 'update'] as const)(
  'keeps an accepted storage %s across token refresh and reads with current credentials',
  async (operation) => {
    const input: CreateStorageProfileInput = {
      technicalName: 'test-disk',
      displayName: 'Old',
      description: '',
      mediaType: 'SSD',
      performanceTier: 'Standard',
      isEnabled: true,
      isDefault: false,
      targetMappings: [{ deploymentTargetId: 'target', storageClassName: 'standard' }],
      allowedResourceTypes: ['pole/redis'],
      tenantAccess: { mode: 'AllTenants', tenantIds: [] },
      sizeLimits: null,
    }
    const mutation = deferred<Awaited<ReturnType<typeof api.createStorageProfile>>>()
    vi.mocked(api.createStorageProfile).mockReturnValue(mutation.promise)
    vi.mocked(api.updateStorageProfile).mockReturnValue(mutation.promise)
    vi.mocked(api.fetchStorageProfiles).mockResolvedValue([])
    listClusters.mockResolvedValue([{ ...readyCluster, id: 'target' }])
    vi.mocked(api.fetchStorageObservation).mockResolvedValue({
      deploymentTargetId: 'target',
      connectionVersion: readyCluster.connection.version,
      observationVersion: null,
      checkedAtUtc: new Date().toISOString(),
      complete: true,
      storageClasses: [],
      persistentVolumes: [],
      persistentVolumeClaims: [],
    })
    let state!: ReturnType<typeof useStorageSettingsManager>
    function Probe({ token }: { token: string }) {
      const value = useStorageSettingsManager({ apiBaseUrl: '/api', token, enabled: true })
      useLayoutEffect(() => {
        state = value
      })
      return null
    }
    await act(async () => {
      root.render(<Probe token="old" />)
    })
    let submit!: Promise<void>
    await act(async () => {
      submit =
        operation === 'create'
          ? state.create(input)
          : state.update('profile', { ...input, revision: 1 })
    })
    await act(async () => {
      root.render(<Probe token="new" />)
    })
    await act(async () => {
      mutation.resolve({ ...input, id: 'profile', revision: 1 })
      await submit
    })
    expect(api.fetchStorageProfiles).toHaveBeenCalledTimes(2)
    expect(api.fetchStorageProfiles).toHaveBeenLastCalledWith(
      '/api',
      'new',
      expect.any(AbortSignal),
    )
    expect(state.profiles).toEqual([])
    expect(state.submitStatus).toBe('success')
  },
)
