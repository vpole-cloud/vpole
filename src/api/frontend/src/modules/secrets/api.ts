// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, buildHeaders, request } from '../../api/transport'
import type {
  ConsumerSecretBinding,
  SavedSecret,
  SecretMetadata,
  SecretInput,
  SecretBindingInput,
  SecretUsage,
  SecretProjection,
} from './types'

const secretProblems: Record<string, string> = {
  'secrets.managed-by-provider':
    'Another resource manages this secret. Change it on the page of that resource.',
  'secrets.git-owned': 'Git manages this. Change it in its Git source.',
  'secrets.not-found': 'This secret was not found in the tenant.',
  'secrets.name-already-exists': 'Another secret in this tenant already has this name.',
  'resource-groups.not-found': 'The selected group is no longer available. Select another one.',
  'secrets.scope-unavailable':
    'The selected group or isolation scope is no longer available. Select another one.',
  'secrets.encryption-unavailable':
    'vPole cannot encrypt values at the moment. Nothing was saved. Try again later.',
  'secrets.version-changed': 'The secret was changed in the meantime. Check it and try again.',
  'secrets.update-conflict': 'The secret was changed at the same moment. Try again.',
  'secrets.mapped-keys-required': 'Keep every key that a resource uses.',
  'secrets.declared-keys-required': 'Git declares the keys. Give a value for exactly these keys.',
  'secrets.registration-unavailable':
    'The group of this secret accepts no changes at the moment. Try again later.',
  'secrets.binding-name-taken': 'Another access has this name.',
  'secrets.binding-not-found': 'This access was removed already.',
  'secrets.sharing-denied': 'Only the resource that manages this secret can use it.',
  'secrets.consumer-unsupported': 'This kind of resource cannot use a secret.',
  'secrets.consumer-unavailable':
    'This resource is no longer available, or it is in another group or isolation scope.',
  'secrets.binding-limit-reached': 'No more resources can use this secret.',
  'secrets.consumer-already-bound': 'This resource already uses the secret.',
  'secrets.unknown-keys': 'The secret no longer has one of the selected keys.',
  'secrets.bindings-remain': 'A resource still uses this secret. Remove its access first.',
}

export class SecretApiError extends ApiError {
  readonly code: string
  constructor(status: number, code: string) {
    super(
      secretProblems[code] ??
        (status === 403
          ? 'Your access does not allow this action.'
          : status === 400
            ? 'Some entries were refused. Check the names, the keys and the values.'
            : 'The request failed. Check the current state before you try again.'),
      status,
    )
    this.name = 'SecretApiError'
    this.code = code
  }
}

// Never expose arbitrary response text, validation messages or request values on a Secret error.
async function secretRequest<T>(
  base: string,
  path: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  method = 'GET',
  body?: unknown,
  version?: string,
): Promise<T> {
  let response: Response
  try {
    response = await request(
      `${base}/api/v1/${path.startsWith('secret-bindings') ? '' : 'secrets'}${path}`,
      {
        method,
        headers: {
          ...buildHeaders(token, tenantId),
          ...(body ? { 'Content-Type': 'application/json' } : {}),
          ...(version ? { 'If-Match': version } : {}),
        },
        cache: 'no-store',
        signal,
        ...(body ? { body: JSON.stringify(body) } : {}),
      },
    )
  } catch {
    if (signal?.aborted) throw new DOMException('Request cancelled', 'AbortError')
    throw new SecretApiError(0, '')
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
        Object.hasOwn(secretProblems, problem.code)
      )
        code = problem.code
    } catch {
      /* Body contents must never escape this transport. */
    }
    throw new SecretApiError(response.status, code)
  }
  if (response.status === 204) return undefined as T
  try {
    return (await response.json()) as T
  } catch {
    throw new SecretApiError(response.status, '')
  }
}

export function fetchSecrets(
  base: string,
  after: string | undefined,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = new URLSearchParams({ pageSize: '50' })
  if (after) query.set('after', after)
  return secretRequest<{ items: SecretMetadata[]; nextCursor: string | null }>(
    base,
    `/?${query}`,
    token,
    tenantId,
    signal,
  )
}
/** The credentials that a resource manages, such as the password of a database. */
export const fetchResourceCredentials = (
  base: string,
  owner: { type: string; id: string },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  // One resource has few of them, far below the largest page.
  secretRequest<{ items: SecretMetadata[] }>(
    base,
    `/?${new URLSearchParams({ ownerType: owner.type, ownerId: owner.id, pageSize: '200' })}`,
    token,
    tenantId,
    signal,
  ).then(({ items }) => items)
/** Every Secret that one resource may use. */
export async function fetchConsumerSecretBindings(
  base: string,
  consumer: { type: string; id: string },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const items: ConsumerSecretBinding[] = []
  let after: string | null = null
  do {
    const query: URLSearchParams = new URLSearchParams({
      consumerType: consumer.type,
      consumerId: consumer.id,
      pageSize: '200',
      ...(after && { after }),
    })
    const page: { items: ConsumerSecretBinding[]; nextCursor: string | null } = await secretRequest(
      base,
      `secret-bindings?${query}`,
      token,
      tenantId,
      signal,
    )
    items.push(...page.items)
    after = page.nextCursor
  } while (after)
  return items
}
export const fetchSecret = (
  base: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) => secretRequest<SecretMetadata>(base, `/${encodeURIComponent(id)}`, token, tenantId, signal)
export const createSecret = (
  base: string,
  input: SecretInput,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) => secretRequest<SavedSecret>(base, '/', token, tenantId, signal, 'POST', input)
/** The version of a secret that a person saw, as a condition of a change: another one answers 412. */
type ReadSecret = Pick<SecretMetadata, 'id' | 'name' | 'revision'>
const versionOf = ({ id, revision }: ReadSecret) => `"${id}.${revision}"`

export const supplySecretValues = (
  base: string,
  secret: ReadSecret,
  values: Record<string, string>,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  secretRequest<SavedSecret>(
    base,
    `/${encodeURIComponent(secret.name)}/values`,
    token,
    tenantId,
    signal,
    'PUT',
    { values },
    versionOf(secret),
  )
export const deleteSecret = (
  base: string,
  secret: ReadSecret,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  secretRequest<void>(
    base,
    `/${encodeURIComponent(secret.name)}`,
    token,
    tenantId,
    signal,
    'DELETE',
    undefined,
    versionOf(secret),
  )
export const fetchSecretUsage = (
  base: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) => secretRequest<SecretUsage[]>(base, `/${encodeURIComponent(id)}/usage`, token, tenantId, signal)
export const fetchSecretProjections = (
  base: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  secretRequest<SecretProjection[]>(
    base,
    `/${encodeURIComponent(id)}/projections`,
    token,
    tenantId,
    signal,
  )
export const bindSecret = (
  base: string,
  secret: string,
  input: SecretBindingInput,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  secretRequest<SavedSecret>(
    base,
    `/${encodeURIComponent(secret)}/bindings`,
    token,
    tenantId,
    signal,
    'POST',
    input,
  )
export const removeSecretBinding = (
  base: string,
  secret: ReadSecret,
  binding: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  secretRequest<void>(
    base,
    `/${encodeURIComponent(secret.name)}/bindings/${encodeURIComponent(binding)}`,
    token,
    tenantId,
    signal,
    'DELETE',
    undefined,
    versionOf(secret),
  )
