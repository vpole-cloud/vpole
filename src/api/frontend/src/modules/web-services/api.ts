// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  ApiError,
  buildHeaders,
  fetchJson,
  request,
  responseError,
  sendJson,
} from '../../api/transport'
import type { PaginatedResponse } from '../../types'
import { currentReplicas } from './formModel'
import type {
  WebService,
  WebServiceSpec,
  WebServiceDeployment,
  WebServiceRecoveryResponse,
} from './types'

/** An update replaces the whole desired state, so a partial change sends the rest as it was read. */
function sendUpdate(
  base: string,
  id: string,
  body: {
    spec: unknown
    exposure: WebService['exposure']['mode']
    replicas: number
    computeProfileId?: string
    tags: string[]
    expectedRevision?: number
  },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<{ id: string; resourceRevision: number; placement: WebServiceDeployment }>(
    `${base}/api/v1/web-services/${encodeURIComponent(id)}`,
    { method: 'PUT', headers: buildHeaders(token, tenantId), signal, body: JSON.stringify(body) },
  )
}

/** Everything that the Configuration page saves. Without a profile the service keeps the current one. */
export function saveWebServiceConfiguration(
  base: string,
  service: WebService,
  configuration: {
    spec: WebServiceSpec
    exposure: WebService['exposure']['mode']
    replicas: number
    computeProfileId?: string
  },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendUpdate(
    base,
    service.id,
    { ...configuration, tags: service.tags ?? [], expectedRevision: service.activeRevision },
    token,
    tenantId,
    signal,
  )
}

export function updateWebServiceDependencies(
  base: string,
  service: WebService,
  config: WebServiceSpec['config'],
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendUpdate(
    base,
    service.id,
    {
      spec: { ...service.spec, config },
      exposure: service.exposure.mode,
      replicas: currentReplicas(service),
      tags: service.tags ?? [],
      expectedRevision: service.activeRevision,
    },
    token,
    tenantId,
    signal,
  )
}

export async function fetchWebServices(
  apiBaseUrl: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  inventory: { pageNumber?: number; pageSize?: number; search?: string } = {},
) {
  const query = new URLSearchParams({
    pageNumber: String(inventory.pageNumber ?? 1),
    pageSize: String(inventory.pageSize ?? 8),
  })
  if (inventory.search?.trim()) query.set('search', inventory.search.trim())
  return fetchJson<PaginatedResponse<WebService>>(`${apiBaseUrl}/api/v1/web-services?${query}`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

export async function fetchWebService(
  apiBaseUrl: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<WebService>(`${apiBaseUrl}/api/v1/web-services/${encodeURIComponent(id)}`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

/** What a new service is made of. A service that vPole builds from source has no image yet. */
export interface NewWebService {
  name: string
  resourceGroupId: string
  isolationScopeId: string
  computeProfileId: string
  replicas: number
  exposure: WebService['exposure']['mode']
  spec: WebServiceSpec
}

export async function createWebService(
  apiBaseUrl: string,
  input: NewWebService,
  token?: string,
  tenantId?: string,
) {
  const { isolationScopeId, computeProfileId, ...service } = input
  return sendJson<{ webServiceId: string }>(`${apiBaseUrl}/api/v1/web-services`, {
    method: 'POST',
    headers: buildHeaders(token, tenantId),
    body: JSON.stringify({
      ...service,
      creationMode: service.spec.image ? 'Image' : 'SourceBuild',
      placement: { isolationScopeId, computeProfileId },
      tags: [],
    }),
  })
}

async function releaseRequest<T>(
  base: string,
  id: string,
  path: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  method = 'GET',
  body?: unknown,
): Promise<T> {
  const response = await request(`${base}/api/v1/web-services/${encodeURIComponent(id)}${path}`, {
    method,
    headers: {
      ...buildHeaders(token, tenantId),
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
    },
    signal,
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
  })
  if (!response.ok) {
    // Only the problem code is used; the server text never reaches the page.
    const { code } = await responseError(response)
    throw new ApiError(
      response.status === 404 && code === 'resource-connections.not-found'
        ? 'The selected release uses a connection that was removed or that you cannot access.'
        : response.status === 409
          ? 'The service has changed since you opened this question. Close it and look at the deployments again.'
          : response.status === 403
            ? 'Your role cannot perform release recovery.'
            : response.status === 404
              ? 'The service or succeeded release is unavailable in this tenant.'
              : response.status === 422
                ? 'Recovery was rejected by current quota, exposure or dependency requirements. Review the current configuration.'
                : 'Release history or recovery is unavailable. Refresh to reconnect.',
      response.status,
    )
  }
  return response.json() as Promise<T>
}

export function redeployWebService(
  base: string,
  id: string,
  expectedRevision: number,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return releaseRequest<WebServiceRecoveryResponse>(
    base,
    id,
    `/redeploy?${new URLSearchParams({ expectedRevision: String(expectedRevision) })}`,
    token,
    tenantId,
    signal,
    'POST',
  )
}

export function rollbackWebService(
  base: string,
  id: string,
  input: { targetRevision: number; expectedRevision: number },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return releaseRequest<WebServiceRecoveryResponse>(
    base,
    id,
    '/rollback',
    token,
    tenantId,
    signal,
    'POST',
    input,
  )
}

export async function deleteWebService(
  apiBaseUrl: string,
  id: string,
  token?: string,
  tenantId?: string,
) {
  const response = await request(`${apiBaseUrl}/api/v1/web-services/${id}`, {
    method: 'DELETE',
    headers: buildHeaders(token, tenantId),
  })

  if (!response.ok) {
    throw await responseError(response)
  }
}
