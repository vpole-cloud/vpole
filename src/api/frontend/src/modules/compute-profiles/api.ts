// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson, sendWithoutResponse } from '../../api/transport'
import type { PaginatedResponse } from '../../api/types'
import type {
  ComputeProfile,
  ComputeProfileUsage,
  CreateComputeProfileInput,
  UpdateComputeProfileInput,
} from './types'

/** The catalog of the installation. Its requests name no tenant, because the role gives no access to one. */
export const computeProfilesApi = (baseUrl: string, credential: () => string | undefined) => {
  const url = (id?: string, rest = '') =>
    `${baseUrl}/api/v1/platform/compute-profiles${id === undefined ? '' : `/${encodeURIComponent(id)}`}${rest}`
  const init = (signal?: AbortSignal) => ({ headers: buildHeaders(credential()), signal })
  return {
    list: (pageNumber: number, pageSize: number, signal?: AbortSignal) =>
      fetchJson<PaginatedResponse<ComputeProfile>>(
        url(
          undefined,
          `?${new URLSearchParams({ pageNumber: `${pageNumber}`, pageSize: `${pageSize}` })}`,
        ),
        init(signal),
      ),
    get: (id: string, signal?: AbortSignal) => fetchJson<ComputeProfile>(url(id), init(signal)),
    usage: (id: string, signal?: AbortSignal) =>
      fetchJson<ComputeProfileUsage>(url(id, '/usage'), init(signal)),
    create: (input: CreateComputeProfileInput, signal?: AbortSignal) =>
      sendJson<ComputeProfile>(url(), {
        ...init(signal),
        method: 'POST',
        body: JSON.stringify(input),
      }),
    update: (id: string, input: UpdateComputeProfileInput, signal?: AbortSignal) =>
      sendJson<ComputeProfile>(url(id), {
        ...init(signal),
        method: 'PUT',
        body: JSON.stringify(input),
      }),
    remove: (id: string, revision: number, signal?: AbortSignal) =>
      sendWithoutResponse(url(id, `?${new URLSearchParams({ revision: `${revision}` })}`), {
        ...init(signal),
        method: 'DELETE',
      }),
  }
}
