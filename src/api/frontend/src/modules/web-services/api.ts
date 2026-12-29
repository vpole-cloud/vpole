// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  ApiError,
  buildHeaders,
  fetchJson,
  request,
  responseError,
  sendJson,
  sendWithoutResponse,
} from '../../api/transport'
import type { ResourceDeletionConnections } from '../../data/resourceDeletion'
import type { PaginatedResponse } from '../../types'
import { currentReplicas } from './formModel'
import type {
  WebService,
  WebServiceSpec,
  WebServiceDeployment,
  WebServiceRecoveryResponse,
} from './types'

type ReadWebService = Pick<WebService, 'id' | 'name' | 'configurationRevision'>

/**
 * Lets a command change the service with this name only while it is still the given one, with the given
 * configuration; otherwise the server answers 412. The value is the `ETag` that a read returns.
 */
const ifUnchanged = ({ id, configurationRevision }: ReadWebService) => ({
  'If-Match': `"${id}.${configurationRevision}"`,
})

/** The specification as a write takes it: with names instead of IDs, and with an image only when no build gives it. */
function writtenSpec({ image, imageAuthority, config, ...spec }: WebServiceSpec) {
  return {
    ...spec,
    image: !imageAuthority || imageAuthority.mode === 'Direct' ? image : null,
    config: {
      ...config,
      connectionEnvironmentReferences: Object.fromEntries(
        Object.entries(config.connectionEnvironmentReferences ?? {}).map(
          ([variable, { connection, valueKind, configurationKey }]) => [
            variable,
            { connection, valueKind, configurationKey: configurationKey ?? null },
          ],
        ),
      ),
      secretEnvironmentReferences: Object.fromEntries(
        Object.entries(config.secretEnvironmentReferences ?? {}).map(
          ([variable, { secret, key }]) => {
            if (secret === null) throw missingSecret()
            return [variable, { secret, key }]
          },
        ),
      ),
    },
  }
}

/** What the server answers when a variable names a Secret that the service cannot use. This one has no name to send. */
function missingSecret() {
  const error = new ApiError(
    'A variable uses a secret that no longer exists.',
    409,
    {},
    'web-services.dependency-unavailable',
  )
  error.problem = { reasonCode: 'SecretBindingUnavailable' }
  return error
}

/** An update replaces the whole desired state, so a partial change sends the rest as it was read. */
export async function updateWebService(
  base: string,
  service: WebService,
  change: {
    spec?: WebServiceSpec
    exposure?: WebService['exposure']['mode']
    replicas?: number
    /** The name of another profile. Without it the service keeps the current one. */
    computeProfile?: string
  },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const { spec = service.spec, computeProfile } = change
  return sendJson<{ id: string; resourceRevision: number; placement: WebServiceDeployment }>(
    `${base}/api/v1/web-services/${encodeURIComponent(service.name)}`,
    {
      method: 'PUT',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(service) },
      signal,
      body: JSON.stringify({
        spec: writtenSpec(spec),
        exposure: change.exposure ?? service.exposure.mode,
        replicas: change.replicas ?? currentReplicas(service),
        tags: service.tags ?? [],
        ...(computeProfile && { placement: { computeProfile } }),
      }),
    },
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
  name: string,
  path: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  method = 'GET',
  body?: unknown,
): Promise<T> {
  const response = await request(`${base}/api/v1/web-services/${encodeURIComponent(name)}${path}`, {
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
  name: string,
  expectedRevision: number,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return releaseRequest<WebServiceRecoveryResponse>(
    base,
    name,
    `/redeploy?${new URLSearchParams({ expectedRevision: String(expectedRevision) })}`,
    token,
    tenantId,
    signal,
    'POST',
  )
}

export function rollbackWebService(
  base: string,
  name: string,
  input: { targetRevision: number; expectedRevision: number },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return releaseRequest<WebServiceRecoveryResponse>(
    base,
    name,
    '/rollback',
    token,
    tenantId,
    signal,
    'POST',
    input,
  )
}

/** What the user must confirm before the service is deleted. */
export async function fetchWebServiceDeletion(
  apiBaseUrl: string,
  name: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<ResourceDeletionConnections>(
    `${apiBaseUrl}/api/v1/web-services/${encodeURIComponent(name)}/deletion`,
    { headers: buildHeaders(token, tenantId), signal },
  )
}

/** The server answers 409 when `confirmedConnections` no longer covers exactly the service's connections. */
export async function deleteWebService(
  apiBaseUrl: string,
  service: ReadWebService,
  confirmedConnections: string | null,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = confirmedConnections ? `?${new URLSearchParams({ confirmedConnections })}` : ''
  return sendWithoutResponse(
    `${apiBaseUrl}/api/v1/web-services/${encodeURIComponent(service.name)}${query}`,
    {
      method: 'DELETE',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(service) },
      signal,
    },
  )
}
