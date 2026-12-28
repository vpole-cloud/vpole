// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import { isResourceName, resourceNameMaximumLength } from '../../data/resourceName'
import type { ConsumerSecretBinding, SecretMetadata } from '../secrets/types'
import type { ResourceEndpointDiscovery } from '../operations/types'
import type { ResourceConnection } from './connectionTypes'
import type { WebService, WebServiceSpec } from './types'

export const secretType = 'pole/secret'
/** The resources that a service can connect to, with the names that commands give their kinds. */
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

/** A variable of the service that a connection or a Secret sets. */
export interface BoundVariable {
  name: string
  /** The connection or the Secret that it names. */
  referenceId: string
  source: VariableSource
}

/** One resource or Secret that a service uses. A database and its password are one. */
export interface ServiceConnection {
  /** The ID of the resource or, for a Secret that nobody manages, of the Secret. */
  id: string
  type: string
  name: string | null
  networks: ResourceConnection[]
  secrets: ConsumerSecretBinding[]
  variables: BoundVariable[]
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
 * What the service uses, and the variables whose connection or Secret is not there. The server refuses every
 * change of a service with a `broken` one. An `unknown` one can name a connection to a group that the reader may
 * not see, and then it works.
 */
export function serviceConnections(
  { spec: { config } }: WebService,
  { networks, names, secrets, seesAll }: ConnectionReads,
): { connections: ServiceConnection[]; broken: BoundVariable[]; unknown: BoundVariable[] } {
  const found = new Map<string, ServiceConnection>()
  const at = (id: string, type: string, name: string | null) => {
    const known = found.get(id)
    if (known) return known
    const created = { id, type, name, networks: [], secrets: [], variables: [] }
    found.set(id, created)
    return created
  }
  const owners = new Map<string, ServiceConnection>()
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
  const variables: BoundVariable[] = [
    ...Object.entries(config.connectionEnvironmentReferences ?? {}).map(([name, reference]) => {
      const { connectionId, valueKind, configurationKey } = reference
      const endpointId = networks.find(({ id }) => id === connectionId)?.endpointId ?? ''
      return {
        name,
        referenceId: connectionId,
        source:
          valueKind === 'Configuration'
            ? ({
                from: 'network',
                endpointId,
                value: valueKind,
                key: configurationKey ?? '',
              } as const)
            : ({ from: 'network', endpointId, value: valueKind } as const),
      }
    }),
    ...Object.entries(config.secretEnvironmentReferences ?? {}).map(
      ([name, { secretId, key }]) => ({
        name,
        referenceId: secretId,
        source: { from: 'secret', secretId, key } as const,
      }),
    ),
  ]
  for (const variable of variables.sort(byName)) {
    const connection = owners.get(variable.referenceId)
    connection?.variables.push(variable)
    const network = connection?.networks.find(({ id }) => id === variable.referenceId)
    if (!connection && variable.source.from === 'network' && !seesAll) unknown.push(variable)
    else if (!connection || network?.status === 'Deleting') broken.push(variable)
  }
  return { connections: [...found.values()].sort(byName), broken, unknown }
}

/** What nobody can do while `count` variables name a connection or a Secret that is not there. */
export const brokenConsequence = ({ gitOps }: Pick<WebService, 'gitOps'>, count: number) =>
  gitOps
    ? `Until ${count === 1 ? 'it is' : 'they are'} removed in Git, Git cannot apply changes of this service, vPole refuses “Deploy again”, and no new build can roll out.`
    : `Until ${count === 1 ? 'it is' : 'they are'} removed, vPole refuses new settings and “Deploy again”, and no new build can roll out.`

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
  { type, networks, secrets, variables }: ServiceConnection,
  placement: Pick<NonNullable<WebService['placement']>, 'deploymentId'> | null,
): ConnectionState {
  if (networks.some(({ status }) => status === 'Deleting'))
    return { label: 'Disconnecting', tone: 'neutral' }
  if (type !== secretType && !networks.length)
    return {
      label: 'Not complete',
      tone: 'warning',
      detail: 'The service may read the credentials, but it cannot reach the resource.',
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
      detail: 'The service can reach the database, but it has neither its password nor variables.',
      incomplete: true,
    }
  const missing = secrets.filter(({ secret }) => secret.missingValueKeys?.length)
  if (missing.length)
    return {
      label: 'Waits for values',
      tone: 'warning',
      detail: `${missing.map(({ secret }) => secret.name).join(', ')} has keys without a value.`,
    }
  const uncovered = secrets.some(
    ({ binding }) =>
      placement &&
      !binding.allDeployments &&
      !binding.deploymentIds.includes(placement.deploymentId),
  )
  if (uncovered)
    return {
      label: 'Not connected',
      tone: 'danger',
      detail:
        'The access to the secret does not include this service. Disconnect it and connect again.',
    }
  const deliveries = secrets.flatMap(({ projections, secret }) =>
    projections.map((delivery) => ({ ...delivery, secret })),
  )
  const refused = deliveries.find(({ health }) => health === 'Failed')
  if (refused)
    return {
      label: 'Not connected',
      tone: 'danger',
      detail: `The secret did not reach the service${refused.failureCode ? ` (${refused.failureCode})` : ''}. vPole tries again by itself.`,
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

const variableName = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/
export const mostBoundVariables = 64

/** What the server would refuse, by the ID of the row. `own` are the names that this connection already has. */
export function rowProblems(
  { spec: { config } }: WebService,
  rows: readonly VariableRow[],
  own: ReadonlySet<string>,
): Record<string, string> {
  const names = rows.map(({ name }) => name.trim())
  const bound = [
    ...Object.keys(config.connectionEnvironmentReferences ?? {}),
    ...Object.keys(config.secretEnvironmentReferences ?? {}),
  ].filter((name) => !own.has(name))
  return Object.fromEntries(
    rows.flatMap(({ id }, index) => {
      const name = names[index]
      const problem = !name
        ? ''
        : !variableName.test(name)
          ? 'Use letters, digits and underscores. Do not start with a digit.'
          : names.indexOf(name) !== index
            ? 'Another field has this name.'
            : Object.hasOwn(config.environmentVariables, name)
              ? 'The service has this variable in its configuration already.'
              : bound.includes(name)
                ? 'Another connection sets this variable.'
                : ''
      return problem ? [[id, problem]] : []
    }),
  )
}

type Config = WebServiceSpec['config']

/** The configuration without the variables `before` and with those of `rows`. */
export function withVariables(
  config: Config,
  before: readonly string[],
  rows: readonly VariableRow[],
  connectionId: (endpointId: string) => string,
): Config {
  const connections = { ...config.connectionEnvironmentReferences }
  const secrets = { ...config.secretEnvironmentReferences }
  for (const name of before) {
    delete connections[name]
    delete secrets[name]
  }
  for (const { source, name: typed } of rows) {
    const name = typed.trim()
    if (!name) continue
    if (source.from === 'secret') secrets[name] = { secretId: source.secretId, key: source.key }
    else
      connections[name] = {
        connectionId: connectionId(source.endpointId),
        valueKind: source.value,
        configurationKey: source.value === 'Configuration' ? source.key : null,
      }
  }
  return {
    ...config,
    connectionEnvironmentReferences: connections,
    secretEnvironmentReferences: secrets,
  }
}

/** A valid name of a connection. Two long names share the room, and the end tells apart what is cut to the same. */
export function connectionNameOf(service: string, resource: string) {
  const full = asName(`${service}-${resource}`)
  const name =
    full.length <= resourceNameMaximumLength
      ? full
      : [asName(service.slice(0, 12)), asName(resource.slice(0, 12)), shortHash(full)].join('-')
  const valid = name.replace(/^[^a-z]+/, '')
  return isResourceName(valid) ? valid : 'connection'
}
const asName = (text: string) =>
  text
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
/** Four characters that depend only on the text. */
const shortHash = (text: string) => {
  let hash = 0
  for (const character of text) hash = (hash * 31 + character.charCodeAt(0)) % 36 ** 4
  return hash.toString(36).padStart(4, '0')
}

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
