// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson } from './transport'
import type {
  AvailableComputeProfile,
  AvailableStorageProfile,
  Cluster,
  PoleResourceType,
} from '../types'

export async function fetchAvailableStorageProfiles(
  apiBaseUrl: string,
  resourceType: PoleResourceType,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = new URLSearchParams({ resourceType })

  return fetchJson<AvailableStorageProfile[]>(
    `${apiBaseUrl}/api/v1/storage-profiles?${query.toString()}`,
    {
      headers: buildHeaders(token, tenantId),
      signal,
    },
  )
}

export const fetchCluster = (
  apiBaseUrl: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  fetchJson<Cluster>(`${apiBaseUrl}/api/v1/cluster`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })

export async function fetchAvailableComputeProfiles(
  apiBaseUrl: string,
  resourceType: PoleResourceType,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = new URLSearchParams({ resourceType })
  return fetchJson<AvailableComputeProfile[]>(
    `${apiBaseUrl}/api/v1/compute-profiles/available?${query.toString()}`,
    { headers: buildHeaders(token, tenantId), signal },
  )
}
