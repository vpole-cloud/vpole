// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  ApiError,
  buildHeaders,
  fetchJson,
  sendJson,
  sendWithoutResponse,
} from '../../api/transport'
import type {
  StorageProfile,
  CreateStorageProfileInput,
  UpdateStorageProfileInput,
  KubernetesStorageClass,
  KubernetesPersistentVolume,
  KubernetesPersistentVolumeClaim,
  StorageObservation,
  StorageProfileUsage,
} from './storageTypes'

export async function fetchStorageProfiles(
  apiBaseUrl: string,
  token?: string,
  signal?: AbortSignal,
) {
  return fetchJson<StorageProfile[]>(`${apiBaseUrl}/api/v1/platform/storage/profiles`, {
    headers: buildHeaders(token),
    signal,
  })
}

/** Counts over all tenants. The role of the reader names none of them. */
export async function fetchStorageProfileUsage(
  apiBaseUrl: string,
  id: string,
  token?: string,
  signal?: AbortSignal,
) {
  return fetchJson<StorageProfileUsage>(
    `${apiBaseUrl}/api/v1/platform/storage/profiles/${encodeURIComponent(id)}/usage`,
    { headers: buildHeaders(token), signal },
  )
}

export async function fetchKubernetesStorageClasses(
  apiBaseUrl: string,
  deploymentTargetId: string,
  token?: string,
  signal?: AbortSignal,
) {
  return fetchJson<KubernetesStorageClass[]>(
    `${apiBaseUrl}/api/v1/platform/storage/storage-classes?${new URLSearchParams({ deploymentTargetId })}`,
    {
      headers: buildHeaders(token),
      signal,
    },
  )
}

export async function fetchKubernetesPersistentVolumes(
  apiBaseUrl: string,
  deploymentTargetId: string,
  token?: string,
  signal?: AbortSignal,
) {
  return fetchJson<KubernetesPersistentVolume[]>(
    `${apiBaseUrl}/api/v1/platform/storage/persistent-volumes?${new URLSearchParams({ deploymentTargetId })}`,
    {
      headers: buildHeaders(token),
      signal,
    },
  )
}

export async function fetchKubernetesPersistentVolumeClaims(
  apiBaseUrl: string,
  deploymentTargetId: string,
  token?: string,
  signal?: AbortSignal,
) {
  return fetchJson<KubernetesPersistentVolumeClaim[]>(
    `${apiBaseUrl}/api/v1/platform/storage/persistent-volume-claims?${new URLSearchParams({ deploymentTargetId })}`,
    {
      headers: buildHeaders(token),
      signal,
    },
  )
}

export async function createStorageProfile(
  apiBaseUrl: string,
  input: CreateStorageProfileInput,
  token?: string,
  signal?: AbortSignal,
) {
  return sendJson<StorageProfile>(`${apiBaseUrl}/api/v1/platform/storage/profiles`, {
    method: 'POST',
    headers: buildHeaders(token),
    signal,
    body: JSON.stringify(input),
  })
}

export async function updateStorageProfile(
  apiBaseUrl: string,
  id: string,
  input: UpdateStorageProfileInput,
  token?: string,
  signal?: AbortSignal,
) {
  return sendJson<StorageProfile>(
    `${apiBaseUrl}/api/v1/platform/storage/profiles/${encodeURIComponent(id)}`,
    {
      method: 'PUT',
      headers: buildHeaders(token),
      signal,
      body: JSON.stringify(input),
    },
  )
}

export async function deleteStorageProfile(
  apiBaseUrl: string,
  id: string,
  revision: number,
  token?: string,
  signal?: AbortSignal,
) {
  return sendWithoutResponse(
    `${apiBaseUrl}/api/v1/platform/storage/profiles/${encodeURIComponent(id)}?${new URLSearchParams({ revision: String(revision) })}`,
    { method: 'DELETE', headers: buildHeaders(token), signal },
  )
}

export async function fetchStorageObservation(
  apiBaseUrl: string,
  deploymentTargetId: string,
  token?: string,
  signal?: AbortSignal,
) {
  const value = await fetchJson<StorageObservation>(
    `${apiBaseUrl}/api/v1/platform/storage/observation?${new URLSearchParams({ deploymentTargetId })}`,
    { headers: buildHeaders(token), signal },
  )
  if (
    !value ||
    typeof value.deploymentTargetId !== 'string' ||
    !Number.isSafeInteger(value.connectionVersion) ||
    value.connectionVersion <= 0 ||
    (value.observationVersion !== null &&
      (!Number.isSafeInteger(value.observationVersion) || value.observationVersion < 0)) ||
    !Number.isFinite(Date.parse(value.checkedAtUtc)) ||
    typeof value.complete !== 'boolean' ||
    !Array.isArray(value.storageClasses) ||
    !Array.isArray(value.persistentVolumes) ||
    !Array.isArray(value.persistentVolumeClaims)
  )
    throw new ApiError('Storage inventory response is unavailable. Refresh to retry.', 502)
  return value
}
