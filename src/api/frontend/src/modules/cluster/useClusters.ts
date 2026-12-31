// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { usePlatformScope } from '../../data/usePlatformScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { clusterApi } from './api'
import { clusterUpdate, type ClusterChanges } from './model'
import type { Cluster, ConnectClusterInput, ConnectionInput, IsolationInput } from './types'

/** `realtime/pilotQueries.ts` refreshes the query with this name. */
const key = ['platform-cluster'] as const

export function useClusters() {
  const { baseUrl, origin } = usePlatformScope()
  return useScopedQuery({
    scope: [baseUrl, undefined],
    key: [...key],
    privileged: true,
    realtime: [{ topic: 'deployment-targets' }],
    load: (signal) => clusterApi(baseUrl, origin.credential).list(signal),
  })
}

/** One write at a time. The answer replaces the shown cluster at once. */
export function useClusterWrites() {
  const { baseUrl, origin } = usePlatformScope()
  const client = clusterApi(baseUrl, origin.credential)
  const { busy, error, clearError, cancel, run } = useScopedMutation(origin.identity)
  /** The state of the cluster decides what the forms of every feature offer. */
  const readAgain = () =>
    void origin.session.client.invalidateQueries({
      predicate: ({ queryKey }) =>
        [...key, 'platform-storage', 'eligibility'].some((name) => queryKey.includes(name)),
      refetchType: 'active',
    })
  const write = async (
    action: (signal: AbortSignal) => Promise<Cluster>,
    accepted?: (cluster: Cluster) => void,
  ) => {
    try {
      await run(action, (cluster) => {
        const queryKey = origin.key([...key])
        origin.session.client.setQueryData(queryKey, {
          value: [cluster],
          identity: JSON.stringify(queryKey),
        })
        accepted?.(cluster)
        readAgain()
      })
    } catch {
      // `error` holds it for the page. A refusal often means that the shown data is old.
      readAgain()
    }
  }
  return {
    busy,
    error,
    clearError,
    cancel,
    connect: (input: ConnectClusterInput, accepted: () => void) =>
      write((signal) => client.connect(input, signal), accepted),
    update: (cluster: Cluster, changes: ClusterChanges, accepted?: () => void) =>
      write(
        (signal) => client.update(cluster.id, clusterUpdate(cluster, changes), signal),
        accepted,
      ),
    confirmIsolation: (id: string, input: IsolationInput, accepted: () => void) =>
      write((signal) => client.confirmIsolation(id, input, signal), accepted),
    replaceCredentials: (
      { id, revision }: Cluster,
      connection: ConnectionInput,
      accepted: () => void,
    ) =>
      write((signal) => client.replaceCredentials(id, { revision, connection }, signal), accepted),
    check: (id: string) => write((signal) => client.check(id, signal)),
  }
}
