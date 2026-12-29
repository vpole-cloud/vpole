// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, buildHeaders, request } from '../../api/transport'
import type { PaginatedResponse, WebServiceDeployment } from '../../types'
import type {
  DomainZoneBindingUsage,
  DomainZoneListItem,
  HostnameBinding,
  TenantDomainZone,
} from './types'

export async function fetchDomainZones(
  apiBaseUrl: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return domainRequest<DomainZoneListItem[]>(apiBaseUrl, '/domain-zones', token, tenantId, signal)
}

const domainProblems: Record<string, string> = {
  'domains.hostname.invalid-name': 'This name is not valid, or it is too long for this zone.',
  'domains.hostname.git-owned': 'This address is managed by GitOps. Change its declaration in Git.',
  'domains.zone.git-owned': 'Git manages this zone. Change its declaration in Git.',
  'domains.zone.name-conflict':
    'Another zone of this tenant has this technical name. Choose another one.',
  'domains.hostname.name-conflict':
    'Another address of this tenant has this technical name. Choose another one.',
  'domains.zone.not-found': 'This zone does not exist any more.',
  'domains.zone.already-reserved':
    'This name is taken already. Choose another one. vPole does not say who has it.',
  'domains.zone.delete.generated':
    'vPole made this zone for the addresses that it generates, so it cannot be removed here.',
  'domains.zone.delete.has-hostname-bindings':
    'An address uses this zone. Remove its addresses first, in the section Configuration of their web services.',
  'domains.zone.delete.conflict':
    'The zone changed at the same moment, so it was not removed. Try again.',
  'domains.zone.delete.reference-removal-rejected':
    'The cluster did not accept the removal, so the zone stays. Try again later.',
  'domains.hostname.already-bound':
    'This address is taken already. Choose another name. vPole does not say who has it.',
  'domains.hostname.zone-target-mismatch':
    'This zone cannot be used with the cluster. Choose another zone.',
  'domains.hostname.zone-not-found': 'This zone does not exist any more. Choose another zone.',
  'domains.hostname.zone-unavailable':
    'This zone cannot be used now. Choose another zone or try again later.',
  'domains.hostname.zone-changed':
    'The zone changed at the same moment, so nothing was saved. Try again.',
  'domains.hostname.not-found': 'This address is removed already.',
  'domains.hostname.delete.generated':
    'vPole made this address, and it stays while the service is open to the internet.',
  'domains.hostname.delete.conflict':
    'The address changed at the same moment, so nothing was removed. Try again.',
  'web-services.private-hostname-unavailable':
    'The service is not open to the internet, so it cannot get an address.',
  'deployment-targets.public-ingress-unavailable':
    'The cluster has no public access. A platform administrator can configure it.',
  'deployment-targets.new-workloads-unavailable':
    'New applications are paused. The cluster does not take new applications at the moment. What already runs keeps running.',
}

export class DomainApiError extends ApiError {
  readonly code: string
  constructor(status: number, code = '') {
    super(
      domainProblems[code] ??
        (status === 403
          ? 'Your access does not include this action.'
          : status === 400
            ? 'A name is not valid. Use letters, digits and hyphens.'
            : 'The request failed. Look at the current state before you try again.'),
      status,
    )
    this.code = code
  }
}

async function domainRequest<T>(
  base: string,
  path: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  method = 'GET',
  body?: unknown,
): Promise<T> {
  let response: Response
  try {
    response = await request(`${base}/api/v1${path}`, {
      method,
      headers: {
        ...buildHeaders(token, tenantId),
        ...(body ? { 'Content-Type': 'application/json' } : {}),
      },
      signal,
      cache: 'no-store',
      ...(body ? { body: JSON.stringify(body) } : {}),
    })
  } catch {
    if (signal?.aborted) throw new DOMException('Request cancelled', 'AbortError')
    throw new DomainApiError(0)
  }
  if (!response.ok) {
    let code = ''
    try {
      const problem: unknown = await response.json()
      if (
        problem &&
        typeof problem === 'object' &&
        'code' in problem &&
        typeof problem.code === 'string' &&
        Object.hasOwn(domainProblems, problem.code)
      )
        code = problem.code
    } catch {
      /* No arbitrary server metadata in conflicts. */
    }
    throw new DomainApiError(response.status, code)
  }
  if (response.status === 204) return undefined as T
  try {
    return (await response.json()) as T
  } catch {
    throw new DomainApiError(response.status)
  }
}

export const fetchDomainZone = (
  base: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  domainRequest<TenantDomainZone>(
    base,
    `/domain-zones/${encodeURIComponent(id)}`,
    token,
    tenantId,
    signal,
  )
export const fetchDomainZoneBindings = (
  base: string,
  id: string,
  { pageNumber, pageSize }: { pageNumber: number; pageSize: number },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  domainRequest<PaginatedResponse<DomainZoneBindingUsage>>(
    base,
    `/domain-zones/${encodeURIComponent(id)}/bindings?pageNumber=${pageNumber}&pageSize=${pageSize}`,
    token,
    tenantId,
    signal,
  )

export async function createDomainZone(
  apiBaseUrl: string,
  input: { label: string; technicalName: string },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return domainRequest<TenantDomainZone>(
    apiBaseUrl,
    '/domain-zones',
    token,
    tenantId,
    signal,
    'POST',
    input,
  )
}

export async function deleteDomainZone(
  apiBaseUrl: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return domainRequest<void>(
    apiBaseUrl,
    `/domain-zones/${encodeURIComponent(id)}`,
    token,
    tenantId,
    signal,
    'DELETE',
  )
}

export async function fetchWebServiceHostnameBindings(
  apiBaseUrl: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return domainRequest<HostnameBinding[]>(
    apiBaseUrl,
    `/web-services/${encodeURIComponent(id)}/hostnames`,
    token,
    tenantId,
    signal,
  )
}

export async function addWebServiceHostnameBinding(
  apiBaseUrl: string,
  name: string,
  input: { tenantDomainZoneId: string; relativeName: string; technicalName: string },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return domainRequest<WebServiceDeployment>(
    apiBaseUrl,
    `/web-services/${encodeURIComponent(name)}/hostnames`,
    token,
    tenantId,
    signal,
    'POST',
    input,
  )
}

export async function deleteWebServiceHostnameBinding(
  apiBaseUrl: string,
  name: string,
  bindingId: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return domainRequest<WebServiceDeployment>(
    apiBaseUrl,
    `/web-services/${encodeURIComponent(name)}/hostnames/${encodeURIComponent(bindingId)}`,
    token,
    tenantId,
    signal,
    'DELETE',
  )
}
