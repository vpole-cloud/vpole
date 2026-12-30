// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { accessRefusal } from '../connections/commands'
import {
  connectedResources,
  type BoundVariable,
  type ConnectionReads,
  type ConnectionSource,
  type VariableRow,
  type VariableSource,
} from '../connections/model'
import { isReserved, isVariableName, savedSettings, specOf } from './configurationModel'
import { functionType } from './pages'
import type { FunctionApp, FunctionRelease, FunctionSpec } from './types'

export const sourceOf = (
  { id, name, resourceGroupId }: FunctionApp,
  /** Undefined while nobody knows it. */
  isolationScopeId?: string,
): ConnectionSource => ({
  type: functionType,
  kind: 'FunctionApp',
  noun: 'function',
  copies: true,
  id,
  name,
  resourceGroupId,
  isolationScopeId,
})

/** The newest release that belongs to this read of the function. */
export const newestRelease = (
  { revision }: Pick<FunctionApp, 'revision'>,
  releases: readonly FunctionRelease[],
) => releases.find(({ revisionNumber }) => revisionNumber <= revision)

const secretVariables = ({ spec }: FunctionRelease): BoundVariable[] =>
  Object.entries(spec.configuration.secretReferences).map(([name, { secretId, key }]) => ({
    name,
    referenceId: secretId,
    source: { from: 'secret', secretId, key },
  }))

/**
 * What a function uses. Its release has only copies of the host and the port of a resource, so nothing says for sure
 * where they come from. A variable that is exactly the host of a connection counts as copied from it.
 */
export function functionConnections(release: FunctionRelease, reads: ConnectionReads) {
  const { connections, broken } = connectedResources(secretVariables(release), reads)
  const plain = Object.entries(release.spec.configuration.environmentVariables)
  return {
    broken,
    connections: connections.map((connection) => {
      const hosts = new Set(
        connection.networks.flatMap(({ targets }) => targets.map(({ host }) => host)),
      )
      return {
        ...connection,
        copied: plain
          .filter(([, value]) => hosts.has(value))
          .map(([name]) => name)
          .sort(),
      }
    }),
  }
}

/**
 * Which release still reads one of these Secrets:
 * - `newest`: the newest one does, so its variables have to go first;
 * - `starting`: only the live one does, and a release without them is on its way;
 * - `live`: only the live one does, and the newest release failed, so it stays live;
 * - `none`: the access can go at once.
 *
 * The access takes the Kubernetes Secret with it. An instance that starts without it cannot run, so a function that
 * scaled to zero would not answer any more.
 */
export type SecretUse = 'newest' | 'starting' | 'live' | 'none'
export const readsSecret = (release: FunctionRelease, secretIds: readonly string[]) =>
  secretVariables(release).some(({ referenceId }) => secretIds.includes(referenceId))
export function secretUse(
  newest: FunctionRelease,
  live: FunctionRelease | null,
  secretIds: readonly string[],
): SecretUse {
  if (readsSecret(newest, secretIds)) return 'newest'
  if (!live || !readsSecret(live, secretIds)) return 'none'
  return newest.status.type === 'failed' ? 'live' : 'starting'
}

interface Named {
  name: string
  secret: boolean
}
/** Whether a release has this variable with this value already. A copy has one only when its value is known. */
export function hasVariable(
  { spec: { configuration } }: FunctionRelease,
  { name, source }: VariableRow,
  valueOf: (source: VariableSource) => string | undefined,
) {
  const { environmentVariables, secretReferences } = configuration
  const at = name.trim()
  return source.from === 'secret'
    ? Object.hasOwn(secretReferences, at) &&
        secretReferences[at].secretId === source.secretId &&
        secretReferences[at].key === source.key
    : Object.hasOwn(environmentVariables, at) && environmentVariables[at] === valueOf(source)
}

/**
 * What the server would refuse, by the ID of the row. `own` are the names that the connection already has. A saved
 * name is free for the value that it has: after a lost answer it was saved already. Two rows never share a name.
 */
export function rowProblems(
  release: FunctionRelease,
  rows: readonly VariableRow[],
  own: ReadonlySet<string>,
  valueOf: (source: VariableSource) => string | undefined,
) {
  const problems: Record<string, string> = {}
  const { configuration } = release.spec
  const saved: Named[] = [
    ...Object.keys(configuration.environmentVariables).map((name) => ({ name, secret: false })),
    ...Object.keys(configuration.secretReferences)
      .filter((name) => !own.has(name))
      .map((name) => ({ name, secret: true })),
  ]
  const typed: Named[] = []
  for (const row of rows) {
    const name = row.name.trim()
    if (!name) continue
    const secret = row.source.from === 'secret'
    // The server compares a plain variable with one from a secret without regard to capital letters.
    const same = (other: Named) =>
      other.secret === secret
        ? other.name === name
        : other.name.toLowerCase() === name.toLowerCase()
    if (!isVariableName(name))
      problems[row.id] = 'Use letters, digits and underscores. The first one is no digit.'
    else if (isReserved(name)) problems[row.id] = 'vPole sets this variable itself.'
    else if (typed.some(same) || (saved.some(same) && !hasVariable(release, row, valueOf)))
      problems[row.id] = 'Another variable has this name.'
    typed.push({ name, secret })
  }
  return problems
}

type Configuration = FunctionSpec['configuration']
/** The variables of a release as a write takes them. Those of a Secret that is gone have no name to write. */
const writtenConfiguration = ({ spec: { configuration } }: FunctionRelease): Configuration => ({
  environmentVariables: configuration.environmentVariables,
  secretReferences: Object.fromEntries(
    Object.entries(configuration.secretReferences).flatMap(([name, { secret, key }]) =>
      secret === null ? [] : [[name, { secret, key }]],
    ),
  ),
})

/** The variables of a Secret that is gone, which a save would drop without a word. `agreed` may go. */
export const droppedVariables = ({ spec }: FunctionRelease, agreed: readonly string[]) =>
  Object.entries(spec.configuration.secretReferences)
    .filter(([name, { secret }]) => secret === null && !agreed.includes(name))
    .map(([name]) => name)

/** Everything that a release runs, with other variables. */
export const specWith = (
  { spec }: FunctionRelease,
  configuration: Configuration,
): FunctionSpec => ({
  ...specOf(savedSettings(spec), {}, spec.image),
  configuration,
})

export function withoutVariables(
  release: FunctionRelease,
  names: readonly string[],
): Configuration {
  const { environmentVariables, secretReferences } = writtenConfiguration(release)
  return {
    environmentVariables,
    secretReferences: Object.fromEntries(
      Object.entries(secretReferences).filter(([name]) => !names.includes(name)),
    ),
  }
}

/** The variables with `rows` in place of the `own` ones of a connection. Values of a resource are copied. */
export function withVariables(
  release: FunctionRelease,
  own: readonly string[],
  rows: readonly VariableRow[],
  {
    copyOf,
    secretName,
  }: {
    copyOf: (source: Extract<VariableSource, { from: 'network' }>) => string
    secretName: (secretId: string) => string
  },
): Configuration {
  const { environmentVariables, secretReferences } = withoutVariables(release, own)
  const next = {
    environmentVariables: { ...environmentVariables },
    secretReferences: { ...secretReferences },
  }
  for (const { name, source } of rows)
    if (source.from === 'secret')
      next.secretReferences[name.trim()] = { secret: secretName(source.secretId), key: source.key }
    else next.environmentVariables[name.trim()] = copyOf(source)
  return next
}

/** Whether a release has exactly these variables. */
export function hasConfiguration(release: FunctionRelease, wanted: Configuration) {
  const text = ({ environmentVariables, secretReferences }: Configuration) =>
    JSON.stringify([
      Object.entries(environmentVariables).sort(([left], [right]) => (left < right ? -1 : 1)),
      Object.entries(secretReferences)
        .sort(([left], [right]) => (left < right ? -1 : 1))
        .map(([name, { secret, key }]) => [name, secret, key]),
    ])
  return (
    Object.keys(release.spec.configuration.secretReferences).length ===
      Object.keys(wanted.secretReferences).length &&
    text(writtenConfiguration(release)) === text(wanted)
  )
}

const refusals: Record<string, string> = {
  'function-apps.version-changed': 'The function was changed at the same moment. Try again.',
  'function-apps.revision-changed': 'The function was changed at the same moment. Try again.',
  'function-apps.pending-revision.exists':
    'Another release started at the same moment. Try again when it is live or has failed.',
  'function-apps.secret-reference-unavailable':
    'A variable names a secret that the function may not read. The list of connections says which one.',
  'secrets.not-found':
    'A variable names a secret that no longer exists. The list of connections says which one.',
}
/** What a command of the section answered, in the words of the page. */
export function connectionRefusal(error: unknown) {
  if (!(error instanceof Error)) return ''
  if (error instanceof ApiError) {
    const known = accessRefusal(error.code, { noun: 'function' })
    if (known) return known
    if (Object.hasOwn(refusals, error.code)) return refusals[error.code]
  }
  // A gateway in front of vPole can also lose the answer after the request arrived. A request that got none fails
  // with a TypeError; the other errors are what the page itself found.
  if (error instanceof ApiError ? [502, 504].includes(error.status) : error instanceof TypeError)
    return 'vPole did not answer, so a step can be done already. Try again: only the rest is done then.'
  return error.message
}
