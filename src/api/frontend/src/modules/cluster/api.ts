// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson } from '../../api/transport'
import type {
  Cluster,
  ConnectClusterInput,
  ConnectionInput,
  IsolationInput,
  UpdateClusterInput,
} from './types'

/** The only client of the cluster's API. Its requests name no tenant. */
export const clusterApi = (baseUrl: string, credential: () => string | undefined) => {
  const root = `${baseUrl}/api/v1/platform/deployment-targets`
  const url = (id: string, rest = '') => `${root}/${encodeURIComponent(id)}${rest}`
  const send = (method: 'POST' | 'PUT', address: string, input?: unknown, signal?: AbortSignal) =>
    sendJson<Cluster>(address, {
      headers: buildHeaders(credential()),
      signal,
      method,
      ...(input !== undefined && { body: JSON.stringify(input) }),
    })
  return {
    /** The installation has one cluster or none, but the API answers with a list. */
    list: (signal?: AbortSignal) =>
      fetchJson<Cluster[]>(root, { headers: buildHeaders(credential()), signal }),
    connect: (input: ConnectClusterInput, signal?: AbortSignal) =>
      send('POST', root, input, signal),
    update: (id: string, input: UpdateClusterInput, signal?: AbortSignal) =>
      send('PUT', url(id), input, signal),
    confirmIsolation: (id: string, input: IsolationInput, signal?: AbortSignal) =>
      send('PUT', url(id, '/network-policy'), input, signal),
    replaceCredentials: (
      id: string,
      input: { revision: number; connection: ConnectionInput },
      signal?: AbortSignal,
    ) => send('PUT', url(id, '/credentials'), input, signal),
    check: (id: string, signal?: AbortSignal) =>
      send('POST', url(id, '/validate'), undefined, signal),
  }
}
