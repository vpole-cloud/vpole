// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import type { AppServices } from '../../shell/contracts'
import type { SecretUsage } from './types'
import type { GroupResources } from './useSecretDeliveries'

/** What the page may say about a resource that uses a Secret. */
export type UserIdentity = { type: string } & (
  | { kind: 'named'; name: string }
  /** Not among the resources the reader sees. The API names it by ID; the page does not. */
  | { kind: 'hidden' }
  | { kind: 'loading' }
  | { kind: 'failed' }
)

export function userIdentity(
  { consumerType, consumerId }: Pick<SecretUsage['binding'], 'consumerType' | 'consumerId'>,
  resources: GroupResources,
  resourceTypes: AppServices['resourceTypes'],
): UserIdentity {
  const type = resourceTypes.find((item) => item.id === consumerType)?.label ?? 'Resource'
  const name = resources.resource?.find(
    (item) => item.resourceTypeId === consumerType && item.resourceId === consumerId,
  )?.displayName
  if (name) return { kind: 'named', name, type }
  if (hasHealthyCurrentQueryData(resources)) return { kind: 'hidden', type }
  return { kind: resources.error ? 'failed' : 'loading', type }
}

/** The resources in one sentence: their names, and only the number of those the reader cannot see. */
export function listUsers(users: readonly UserIdentity[]) {
  const names = users.flatMap((user) => (user.kind === 'named' ? [user.name] : []))
  const rest = users.length - names.length
  const hidden = users.every((user) => user.kind === 'named' || user.kind === 'hidden')
    ? ' that you cannot see'
    : ''
  if (rest) names.push(`${rest} ${rest === 1 ? 'resource' : 'resources'}${hidden}`)
  return names.length > 1 ? `${names.slice(0, -1).join(', ')} and ${names.at(-1)}` : names.join('')
}
