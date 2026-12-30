// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import { suspensionText } from '../../ui/deletion/deletionTexts'
import { pairName } from '../../data/resourceName'
import type { ResourceEndpointDiscovery } from '../operations/types'
import type { ConsumerSecretBinding, SecretMetadata } from '../secrets/types'
import type { ResourceConnection } from './types'

export const secretType = 'pole/secret'
/** The resources that an application can connect to, with the names that commands give their kinds. */
export const connectableKinds: Record<string, { kind: string; label: string }> = {
  'pole/postgresql': { kind: 'PostgresCluster', label: 'PostgreSQL' },
  'pole/redis': { kind: 'RedisService', label: 'Redis' },
  'pole/seaweedfs': { kind: 'SeaweedFSService', label: 'SeaweedFS' },
  'pole/web-service': { kind: 'WebService', label: 'Web service' },
}

/** What a variable gets its value from. */
export type VariableSource =
  | { from: 'network'; endpointId: string; value: 'Host' | 'Port' }
  | { from: 'network'; endpointId: string; value: 'Configuration'; key: string }
  | { from: 'secret'; secretId: string; key: string }
export const sourceKey = (source: VariableSource) =>
  source.from === 'secret'
    ? `secret:${source.secretId}:${source.key}`
    : `network:${source.endpointId}:${source.value}${source.value === 'Configuration' ? `:${source.key}` : ''}`

/** A variable of an application that a connection or a Secret sets. */
export interface BoundVariable {
  name: string
  /** The connection or the Secret that it names. */
  referenceId: string
  source: VariableSource
}

/** The application that the connections start from. */
export interface ConnectionSource {
  type: string
  /** The name that commands give its kind. */
  kind: string
  /** The word for it in a sentence. */
  noun: 'service' | 'function'
  /** Its variables get a copy of the host and other values, and do not follow the resource. */
  copies?: true
  id: string
  name: string
  resourceGroupId: string
  /** Undefined when nobody told it; the server refuses a secret of another one. */
  isolationScopeId: string | undefined
}

/** One resource or Secret that an application uses. A database and its password are one. */
export interface ConnectedResource {
  /** The ID of the resource or, for a Secret that nobody manages, of the Secret. */
  id: string
  type: string
  name: string | null
  networks: ResourceConnection[]
  secrets: ConsumerSecretBinding[]
  variables: BoundVariable[]
  /** The variables that are exactly a host of `networks`, for an application that copies values. */
  copied?: string[]
}

const byName = (left: { name: string | null }, right: { name: string | null }) =>
  (left.name ?? '').localeCompare(right.name ?? '')

export interface ConnectionReads {
  networks: readonly ResourceConnection[]
  /** The names of the resources, as far as they are known, by the ID of the resource. */
  names: ReadonlyMap<string, string | null>
  secrets: readonly ConsumerSecretBinding[]
  /** Whether the reader sees the connections to every group. Otherwise a connection that is not listed can exist. */
  seesAll: boolean
}

/**
 * What an application uses, and the variables whose connection or Secret is not there or suspended. The server refuses every
 * change with a `broken` one. An `unknown` one can name a connection to a group that the reader may not see, and
 * then it works.
 */
export function connectedResources(
  variables: readonly BoundVariable[],
  { networks, names, secrets, seesAll }: ConnectionReads,
): { connections: ConnectedResource[]; broken: BoundVariable[]; unknown: BoundVariable[] } {
  const found = new Map<string, ConnectedResource>()
  const at = (id: string, type: string, name: string | null) => {
    const known = found.get(id)
    if (known) return known
    const created: ConnectedResource = { id, type, name, networks: [], secrets: [], variables: [] }
    found.set(id, created)
    return created
  }
  const owners = new Map<string, ConnectedResource>()
  for (const network of networks) {
    const { destinationResourceId: id, destinationResourceType: type } = network
    const connection = at(id, type, names.get(id) ?? network.name)
    connection.networks.push(network)
    owners.set(network.id, connection)
  }
  for (const item of secrets) {
    const { secret } = item
    const { managedBy } = secret
    const connection = managedBy
      ? at(
          managedBy.resourceId,
          managedBy.resourceType,
          names.get(managedBy.resourceId) ?? secret.name,
        )
      : at(secret.id, secretType, secret.name)
    connection.secrets.push(item)
    owners.set(secret.id, connection)
  }
  const broken: BoundVariable[] = []
  const unknown: BoundVariable[] = []
  for (const variable of [...variables].sort(byName)) {
    const connection = owners.get(variable.referenceId)
    connection?.variables.push(variable)
    const network = connection?.networks.find(({ id }) => id === variable.referenceId)
    if (!connection && variable.source.from === 'network' && !seesAll) unknown.push(variable)
    else if (!connection || ['Deleting', 'Suspended'].includes(network?.status ?? ''))
      broken.push(variable)
  }
  return { connections: [...found.values()].sort(byName), broken, unknown }
}

/** The variables whose connection waits for the restore of its resource. The other broken ones name nothing. */
export const suspendedVariables = (
  broken: readonly BoundVariable[],
  connections: readonly ConnectedResource[],
) => {
  const suspended = new Set(
    connections
      .flatMap(({ networks }) => networks)
      .filter(({ status }) => status === 'Suspended')
      .map(({ id }) => id),
  )
  return broken.filter(({ referenceId }) => suspended.has(referenceId))
}

const settled = (status: string) => ['Applied', 'Completed'].includes(status)

export interface ConnectionState {
  label: string
  tone: StatusTone
  /** What is wrong, or what the reader can do. */
  detail?: string
  /** One half is missing that the connection does not work without. */
  incomplete?: true
}

export function connectionState(
  { type, networks, secrets, variables }: ConnectedResource,
  { noun, copies }: Pick<ConnectionSource, 'noun' | 'copies'>,
): ConnectionState {
  if (networks.some(({ status }) => status === 'Deleting'))
    return { label: 'Disconnecting', tone: 'neutral' }
  const suspended = networks.find(({ status }) => status === 'Suspended')
  if (suspended)
    return { label: 'Suspended', tone: 'neutral', detail: suspensionText(suspended.suspension) }
  if (type !== secretType && !networks.length)
    return {
      label: 'Not complete',
      tone: 'warning',
      detail: `The ${noun} may read the credentials, but it cannot reach the resource.`,
      incomplete: true,
    }
  const failure =
    networks.flatMap(({ targets }) => targets).find(({ status }) => status === 'Failed') ?? null
  if (failure)
    return {
      label: 'Not connected',
      tone: 'danger',
      detail: `Network access could not be opened${failure.failureCode ? ` (${failure.failureCode})` : ''}. vPole tries again by itself.`,
    }
  if (type === 'pole/postgresql' && !secrets.length && !variables.length)
    return {
      label: 'Not complete',
      tone: 'warning',
      detail: copies
        ? `The ${noun} can reach the database, but it may not read its password.`
        : `The ${noun} can reach the database, but it has neither its password nor variables.`,
      incomplete: true,
    }
  const missing = secrets.filter(({ secret }) => secret.missingValueKeys?.length)
  if (missing.length)
    return {
      label: 'Waits for values',
      tone: 'warning',
      detail: `${missing.map(({ secret }) => secret.name).join(', ')} has keys without a value.`,
    }
  const deliveries = secrets.flatMap(({ projections, secret }) =>
    projections.map((delivery) => ({ ...delivery, secret })),
  )
  const refused = deliveries.find(({ health }) => health === 'Failed')
  if (refused)
    return {
      label: 'Not connected',
      tone: 'danger',
      detail: `The secret did not reach the ${noun}${refused.failureCode ? ` (${refused.failureCode})` : ''}. vPole tries again by itself.`,
    }
  const connecting =
    networks.some(
      ({ targets }) => !targets.length || targets.some(({ status }) => !settled(status)),
    ) ||
    secrets.some(({ projections }) => !projections.length) ||
    deliveries.some(
      ({ health, appliedVersion, secret }) =>
        health !== 'Ready' || appliedVersion !== secret.currentVersion,
    )
  return connecting ? { label: 'Connecting', tone: 'info' } : { label: 'Connected', tone: 'done' }
}

/** One value that a resource or a Secret offers to variables. */
export interface OfferedValue {
  source: VariableSource
  label: string
  /** The variable that vPole suggests. */
  name: string
}

const prefixes: Record<string, string> = {
  'pole/postgresql': 'DB',
  'pole/redis': 'REDIS',
  'pole/seaweedfs': 'S3',
}
const asVariable = (text: string) =>
  text
    .toUpperCase()
    .replace(/[^A-Z0-9]+/g, '_')
    .replace(/^_+|_+$/g, '')
    .replace(/^(?=\d)/, '_')
/** The start of the variables that belong to one resource. */
export const variablePrefix = (name: string) => asVariable(name) || 'RESOURCE'
const shortNames: Record<string, string> = { USERNAME: 'USER', DATABASE: 'NAME' }
const labels: Record<string, string> = { username: 'User', password: 'Password' }
/** The server sorts keys by name, and people read a user before its password. */
const userFirst = (a: string, b: string) => Number(b === 'username') - Number(a === 'username')

export function offeredValues(
  { type, name }: { type: string; name: string },
  endpoint: ResourceEndpointDiscovery['endpoints'][number] | undefined,
  secrets: readonly Pick<SecretMetadata, 'id' | 'name' | 'keyNames'>[],
  prefix = prefixes[type] ?? variablePrefix(name),
): OfferedValue[] {
  const several = secrets.length > 1
  const network: OfferedValue[] = endpoint
    ? [
        {
          source: { from: 'network', endpointId: endpoint.id, value: 'Host' },
          label: 'Host',
          name: `${prefix}_HOST`,
        },
        {
          source: { from: 'network', endpointId: endpoint.id, value: 'Port' },
          label: 'Port',
          name: `${prefix}_PORT`,
        },
        ...endpoint.configuration.map(({ key, displayName }) => {
          const short = asVariable(key)
          return {
            source: {
              from: 'network',
              endpointId: endpoint.id,
              value: 'Configuration',
              key,
            } as const,
            label: displayName,
            name: `${prefix}_${type === 'pole/redis' ? short : (shortNames[short] ?? short)}`,
          }
        }),
      ]
    : []
  return [
    ...network,
    ...secrets.flatMap((secret) =>
      [...secret.keyNames].sort(userFirst).map((key) => {
        const own = asVariable(key)
        const short = shortNames[own] ?? own
        return {
          source: { from: 'secret', secretId: secret.id, key } as const,
          label: `${labels[key] ?? key}${several ? ` of ${secret.name}` : ''}`,
          name:
            type === secretType
              ? own
              : `${prefix}_${several ? `${asVariable(secret.name)}_` : ''}${short}`,
        }
      }),
    ),
  ]
}

/** A variable in the form. An empty name adds nothing. */
export interface VariableRow {
  id: string
  source: VariableSource
  name: string
}

export const rowsOf = (variables: readonly BoundVariable[]): VariableRow[] =>
  variables.map(({ name, source }) => ({ id: `saved:${name}`, source, name }))

export const connectionNameOf = (source: string, resource: string) =>
  pairName(source, resource, 'connection')

/** Whether two lists name the same variables with the same values. */
export const sameVariables = (left: readonly VariableRow[], right: readonly VariableRow[]) => {
  const text = (rows: readonly VariableRow[]) =>
    rows
      .filter(({ name }) => name.trim())
      .map(({ name, source }) => `${name.trim()}=${sourceKey(source)}`)
      .sort()
      .join('\n')
  return text(left) === text(right)
}
