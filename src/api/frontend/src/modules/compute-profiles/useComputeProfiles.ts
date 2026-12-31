// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchPlatformDeploymentTargets } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { computeProfilesApi } from './api'
import { describeReplacedDefault } from './model'
import type { ComputeProfile, CreateComputeProfileInput, UpdateComputeProfileInput } from './types'

/** `realtime/pilotQueries.ts` refreshes the queries with this name. */
const namespace = 'platform-compute'

function usePlatformApi() {
  const { api } = useAppServices()
  // Without the tenant: its switch changes nothing here, and no request may name it.
  const origin = useApiScope({ baseUrl: api.baseUrl, token: api.token, privileged: true })
  return {
    baseUrl: api.baseUrl,
    origin,
    client: computeProfilesApi(api.baseUrl, origin.credential),
  }
}

export function useComputeProfilePage(pageNumber: number, pageSize: number) {
  const { baseUrl, client } = usePlatformApi()
  return useScopedQuery({
    scope: [baseUrl, undefined],
    key: [namespace, 'inventory', pageNumber, pageSize],
    privileged: true,
    keepPrevious: true,
    realtime: [{ topic: 'compute-profiles' }],
    load: (signal) => client.list(pageNumber, pageSize, signal),
  })
}

/** Says what another default profile replaces. The server lists the one default profile first. */
export function useDefaultProfileHint() {
  const { resource, failure } = useComputeProfilePage(1, 1)
  return `Exactly one profile is the default. ${describeReplacedDefault(resource?.items, Boolean(failure))}`.trim()
}

export function useComputeProfile(id: string, enabled = true) {
  const { baseUrl, client } = usePlatformApi()
  return useScopedQuery({
    scope: [baseUrl, undefined],
    key: [namespace, 'detail', id],
    enabled,
    privileged: true,
    realtime: [{ topic: 'compute-profiles', resourceId: id }],
    load: (signal) => client.get(id, signal),
  })
}

/** Nothing announces a change of these numbers, so every opened page and dialog reads them again. */
export function useComputeProfileUsage(id: string) {
  const { baseUrl, client } = usePlatformApi()
  return useScopedQuery({
    scope: [baseUrl, undefined],
    key: [namespace, 'usage', id],
    privileged: true,
    load: (signal) => client.usage(id, signal),
  })
}

export function useClusters() {
  const { baseUrl, origin } = usePlatformApi()
  return useScopedQuery({
    scope: [baseUrl, undefined],
    key: [namespace, 'clusters'],
    privileged: true,
    realtime: [{ topic: 'deployment-targets' }],
    load: (signal) => fetchPlatformDeploymentTargets(baseUrl, origin.credential(), signal),
  })
}

/** One write at a time. Afterwards the catalog is read again, and so are the sizes that forms offer. */
export function useComputeProfileWrites() {
  const { origin, client } = usePlatformApi()
  const { busy, error, clearError, run } = useScopedMutation(origin.identity)
  const readAgain = () =>
    void origin.session.client.invalidateQueries({
      predicate: ({ queryKey }) =>
        queryKey.includes(namespace) ||
        (queryKey.includes('eligibility') && queryKey.includes('compute-profiles')),
      refetchType: 'active',
    })
  const write = async <T>(
    action: (signal: AbortSignal) => Promise<T>,
    accepted: (value: T) => void,
  ) => {
    try {
      await run(action, (value) => {
        accepted(value)
        readAgain()
      })
    } catch {
      // `error` holds it for the form or the dialog. A refusal often means that the shown data is old.
      readAgain()
    }
  }
  /** The answer replaces the shown profile at once, so the form does not fall back to the old values. */
  const store = (profile: ComputeProfile) => {
    const queryKey = origin.key([namespace, 'detail', profile.id])
    origin.session.client.setQueryData(queryKey, {
      value: profile,
      identity: JSON.stringify(queryKey),
    })
  }
  return {
    busy,
    error,
    clearError,
    create: (input: CreateComputeProfileInput, accepted: (profile: ComputeProfile) => void) =>
      write((signal) => client.create(input, signal), accepted),
    update: (id: string, input: UpdateComputeProfileInput, accepted: () => void) =>
      write(
        (signal) => client.update(id, input, signal),
        (profile) => {
          store(profile)
          accepted()
        },
      ),
    remove: ({ id, revision }: ComputeProfile, accepted: () => void) =>
      write((signal) => client.remove(id, revision, signal), accepted),
  }
}
