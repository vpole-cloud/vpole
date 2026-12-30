// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  connectedResources,
  type BoundVariable,
  type ConnectionReads,
  type ConnectionSource,
  type VariableRow,
} from '../connections/model'
import type { ResourceConnection } from '../connections/types'
import { webServiceType } from './pages'
import type { WebService, WebServiceSpec } from './types'

export const sourceOf = ({
  id,
  name,
  resourceGroupId,
  isolationScopeId,
}: WebService): ConnectionSource => ({
  type: webServiceType,
  kind: 'WebService',
  noun: 'service',
  id,
  name,
  resourceGroupId,
  // None is not the same as one that nobody told.
  isolationScopeId: isolationScopeId ?? '',
})

/** The variables that follow a connection or name a Secret. */
function boundVariables(
  { spec: { config } }: WebService,
  networks: readonly ResourceConnection[],
): BoundVariable[] {
  return [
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
}

export const serviceConnections = (service: WebService, reads: ConnectionReads) =>
  connectedResources(boundVariables(service, reads.networks), reads)

/** What nobody can do while `count` variables name a connection or a Secret that is not there. */
export const brokenConsequence = (
  { gitOps }: Pick<WebService, 'gitOps'>,
  count: number,
  restorable = false,
) => {
  const until = `Until ${restorable ? 'then, or until ' : ''}${count === 1 ? 'it is' : 'they are'} removed`
  return gitOps
    ? `${until} in Git, Git cannot apply changes of this service, vPole refuses “Deploy again”, and no new build can roll out.`
    : `${until}, vPole refuses new settings and “Deploy again”, and no new build can roll out.`
}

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

/** What the variables of the rows name. */
export interface ReferenceNames {
  connection: (endpointId: string) => { id: string; name: string }
  secret: (secretId: string) => string
}

/** The configuration without the variables `before` and with those of `rows`. */
export function withVariables(
  config: Config,
  before: readonly string[],
  rows: readonly VariableRow[],
  names: ReferenceNames,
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
    if (source.from === 'secret') {
      const { secretId, key } = source
      secrets[name] = { secretId, secret: names.secret(secretId), key }
    } else {
      const connection = names.connection(source.endpointId)
      connections[name] = {
        connectionId: connection.id,
        connection: connection.name,
        valueKind: source.value,
        configurationKey: source.value === 'Configuration' ? source.key : null,
      }
    }
  }
  return {
    ...config,
    connectionEnvironmentReferences: connections,
    secretEnvironmentReferences: secrets,
  }
}
