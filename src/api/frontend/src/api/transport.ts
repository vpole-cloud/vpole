// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// All HTTP I/O passes through this transport; feature clients own routes and DTO mapping.
export const request = (input: RequestInfo | URL, init?: RequestInit) => fetch(input, init)

export const buildHeaders = (token?: string, tenantId?: string) => {
  const headers: Record<string, string> = {
    Accept: 'application/json',
  }

  if (token) {
    headers.Authorization = `Bearer ${token}`
  }

  if (tenantId) {
    headers['X-Pole-Tenant-ID'] = tenantId
  }

  return headers
}

export class ApiError extends Error {
  readonly status: number
  readonly code: string
  fieldErrors: Record<string, string[]>
  /** The quota that refused the request. */
  quota?: { key: string; limit: number; requested: number }
  /** The fields of the problem, for a feature that explains its own codes. */
  problem?: Readonly<Record<string, unknown>>
  constructor(
    message: string,
    status: number,
    fieldErrors: Record<string, string[]> = {},
    code = '',
  ) {
    super(message)
    this.name = 'ApiError'
    this.code = code
    this.status = status
    this.fieldErrors = fieldErrors
  }
}

export function validationMessage(error: unknown, field: string): string {
  if (!(error instanceof ApiError)) return ''
  return Object.entries(error.fieldErrors)
    .filter(([path]) => {
      const normalized = path
        .replace(/^body\./i, '')
        .replace(/\[\d+\]/g, '')
        .toLowerCase()
      return normalized === field.toLowerCase() || normalized.startsWith(`${field.toLowerCase()}.`)
    })
    .flatMap(([, messages]) => messages)
    .join(' ')
}

export async function responseError(response: Response): Promise<ApiError> {
  const text = await response.text()
  const fallback = text || `Request failed with status ${response.status}`
  try {
    const problem: unknown = JSON.parse(text)
    if (!problem || typeof problem !== 'object') return new ApiError(fallback, response.status)
    const value = problem as Partial<
      Record<'detail' | 'title' | 'errors' | 'code' | 'quota' | 'limit' | 'requested', unknown>
    >
    const fields: Record<string, string[]> = {}
    if (value.errors && typeof value.errors === 'object') {
      for (const [key, messages] of Object.entries(value.errors)) {
        if (Array.isArray(messages))
          fields[key] = messages.filter((message): message is string => typeof message === 'string')
      }
    }
    const description =
      typeof value.detail === 'string'
        ? value.detail
        : typeof value.title === 'string'
          ? value.title
          : ''
    const messages = Object.values(fields).flat().join(' ')
    const error = new ApiError(
      [description, messages].filter(Boolean).join(' ') || fallback,
      response.status,
      fields,
      typeof value.code === 'string' ? value.code : '',
    )
    const { quota, limit, requested } = value
    if (typeof quota === 'string' && typeof limit === 'number' && typeof requested === 'number')
      error.quota = { key: quota, limit, requested }
    error.problem = value
    return error
  } catch {
    return new ApiError(fallback, response.status)
  }
}

export async function fetchJson<T>(input: RequestInfo | URL, init?: RequestInit): Promise<T> {
  const response = await request(input, init)

  if (!response.ok) {
    throw await responseError(response)
  }

  return (await response.json()) as T
}

export async function sendJson<T>(input: RequestInfo | URL, init: RequestInit): Promise<T> {
  return fetchJson<T>(input, {
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...(init.headers ?? {}),
    },
  })
}

export async function sendWithoutResponse(input: RequestInfo | URL, init: RequestInit) {
  const response = await request(input, init)
  if (!response.ok) {
    throw await responseError(response)
  }
}
