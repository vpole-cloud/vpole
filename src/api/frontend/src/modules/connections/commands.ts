// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { bindSecret, fetchConsumerSecretBindings, removeSecretBinding } from '../secrets/api'
import type { ConsumerSecretBinding } from '../secrets/types'
import { createResourceConnection, deleteResourceConnection, fetchNetworksFrom } from './api'
import { connectableKinds, type ConnectionSource, type VariableRow } from './model'
import type { ResourceConnection } from './types'

export interface ConnectCommand {
  resource: { type: string; id: string; name: string }
  /** The endpoint that the application has to reach, or null for a Secret. */
  endpointId: string | null
  connectionName: string
  /** The Secrets that the application has to be able to read, with the name of its access to each. */
  secrets: readonly { id: string; name: string; accessName: string }[]
  /** The variables when the form was opened. */
  before: readonly VariableRow[]
  rows: readonly VariableRow[]
}
export type ConnectStep = 'network' | 'secret' | 'variables'

/** Somebody else changed the same variables while the form was open. */
export class VariablesChanged extends Error {}

/**
 * Whether nobody knows if vPole got the request: a gateway in front of it can lose the answer, and a request without
 * any answer fails with a TypeError. The other errors are refusals, or what the page itself found.
 */
export const hasNoAnswer = (error: unknown) =>
  error instanceof ApiError ? [502, 504].includes(error.status) : error instanceof TypeError

/** Where the commands go, and for whom. */
export interface CommandScope {
  base: string
  tenantId?: string
  credential: () => string | undefined
  signal: AbortSignal
  source: ConnectionSource
}

export const readNetworks = ({ base, tenantId, credential, signal, source }: CommandScope) =>
  fetchNetworksFrom(base, source, credential(), tenantId, signal)
export const readBindings = ({ base, tenantId, credential, signal, source }: CommandScope) =>
  fetchConsumerSecretBindings(base, source, credential(), tenantId, signal)

/**
 * Opens the network and gives the access to the Secrets, as far as they are not there. No transaction covers the
 * commands behind one connection, so each press reads first what exists and does only the rest. That is also how a
 * request without an answer is never sent twice.
 */
export async function openAccess(
  scope: CommandScope,
  { resource, endpointId, connectionName, secrets: wanted }: ConnectCommand,
  onStep: (step: ConnectStep) => void,
) {
  const { base, tenantId, credential, signal, source } = scope
  const networks = await readNetworks(scope)
  let created: { id: string; name: string } | undefined
  const toEndpoint = networks.filter(
    (item) => item.destinationResourceId === resource.id && item.endpointId === endpointId,
  )
  if (endpointId !== null && !toEndpoint.some(({ status }) => status !== 'Deleting')) {
    if (toEndpoint.length)
      throw new Error(
        `${resource.name} is still being disconnected. Try again when it has left the list.`,
      )
    const { id } = await createResourceConnection(
      base,
      {
        name: connectionName,
        source: { kind: source.kind, name: source.name },
        destination: { kind: connectableKinds[resource.type].kind, name: resource.name },
        endpoint: endpointId,
      },
      credential(),
      tenantId,
      signal,
    )
    created = { id, name: connectionName }
    onStep('network')
  }
  const secrets = await readBindings(scope)
  const absent = wanted.filter(({ id }) => !secrets.some(({ secret }) => secret.id === id))
  for (const { name, accessName } of absent)
    await bindSecret(
      base,
      name,
      { name: accessName, consumer: { kind: source.kind, name: source.name }, keyMappings: {} },
      credential(),
      tenantId,
      signal,
    )
  if (absent.length) onStep('secret')
  return { networks, secrets, created }
}

/** Takes the access to the Secrets away and closes the networks, as far as `reads` still has them. */
export async function closeAccess(
  { base, tenantId, credential, signal }: CommandScope,
  reads: { networks: readonly ResourceConnection[]; secrets: readonly ConsumerSecretBinding[] },
  parts: { networkIds: readonly string[]; secretIds: readonly string[] },
  onStep: (step: ConnectStep) => void,
) {
  for (const { secret, binding } of reads.secrets)
    if (parts.secretIds.includes(secret.id))
      await removeSecretBinding(base, secret, binding.name, credential(), tenantId, signal)
  if (parts.secretIds.length) onStep('secret')
  for (const network of reads.networks)
    if (parts.networkIds.includes(network.id) && network.status !== 'Deleting')
      await deleteResourceConnection(base, network, credential(), tenantId, signal)
}

/** What a command about a network or a Secret answered, in the words of the page. */
const refusals = (noun: string): Record<string, string> => ({
  'resource-connections.name-exists':
    'Another connection has this name. Give this one another name under More settings.',
  'resource-connections.source-has-no-placement': `The ${noun} does not run yet, so it cannot connect.`,
  'resource-connections.destination-has-no-placement':
    'The resource does not run yet. Try again when it does.',
  'resource-connections.deployment-deleting': 'One of the two is being deleted.',
  'resource-connections.version-changed':
    'The connection was changed at the same moment. Try again.',
  'resource-connections.deletion-conflict':
    'The connection was changed at the same moment. Try again.',
  'secrets.binding-name-taken':
    'Another access has this name. Give this one another name under More settings.',
  'secrets.version-changed': 'The secret was changed at the same moment. Try again.',
})
export const accessRefusal = (
  code: string | undefined,
  { noun }: Pick<ConnectionSource, 'noun'>,
) => {
  const known = refusals(noun)
  return code && Object.hasOwn(known, code) ? known[code] : undefined
}
