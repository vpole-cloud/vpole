// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { rowsOf, sameVariables, secretType } from '../connections/model'
import type { ResourceConnection } from '../connections/types'
import type { ConsumerSecretBinding } from '../secrets/types'
import { brokenConsequence, rowProblems, serviceConnections, withVariables } from './connections'
import type { WebService } from './types'

const host = (connectionId: string) => ({
  connectionId,
  connection: 'shop-orders',
  valueKind: 'Host' as const,
  configurationKey: null,
})
const service = {
  spec: {
    config: {
      environmentVariables: { LOG_LEVEL: 'info' },
      connectionEnvironmentReferences: { DB_HOST: host('net-1') },
      secretEnvironmentReferences: {
        DB_PASSWORD: { secretId: 'sec-1', secret: 'orders-app', key: 'password' },
      },
    },
  },
} as unknown as WebService
const network = (changes: Partial<ResourceConnection> = {}) =>
  ({
    id: 'net-1',
    name: 'shop-orders',
    destinationResourceId: 'pg-1',
    destinationResourceType: 'pole/postgresql',
    endpointId: 'postgres',
    status: 'Applied',
    targets: [{ phase: 'Apply', status: 'Applied', host: 'h', port: 1, failureCode: null }],
    ...changes,
  }) as ResourceConnection
const secret = (changes: object = {}, binding: object = {}, projection: object | null = {}) =>
  ({
    secret: {
      id: 'sec-1',
      name: 'orders-app',
      currentVersion: 2,
      managedBy: { resourceType: 'pole/postgresql', resourceId: 'pg-1' },
      ...changes,
    },
    binding: { id: 'b-1', name: 'shop-orders', ...binding },
    projections: projection ? [{ health: 'Ready', appliedVersion: 2, ...projection }] : [],
  }) as unknown as ConsumerSecretBinding
const reads = { networks: [network()], secrets: [secret()], names: new Map(), seesAll: true }

it('joins a database and its password, and keeps an ordinary secret apart', () => {
  const { connections, broken } = serviceConnections(service, {
    ...reads,
    names: new Map([['pg-1', 'orders']]),
    secrets: [secret(), secret({ id: 'sec-2', name: 'api-key', managedBy: null })],
  })
  expect(connections.map(({ id, type, name }) => [id, type, name])).toEqual([
    ['sec-2', secretType, 'api-key'],
    ['pg-1', 'pole/postgresql', 'orders'],
  ])
  expect(connections[1].variables.map(({ name }) => name)).toEqual(['DB_HOST', 'DB_PASSWORD'])
  expect(broken).toEqual([])
})

it('tells a variable without a connection from one whose connection can be hidden', () => {
  const names = (reads: Parameters<typeof serviceConnections>[1]) => {
    const { broken, unknown } = serviceConnections(service, reads)
    return [broken.map(({ name }) => name), unknown.map(({ name }) => name)]
  }
  expect(names({ ...reads, networks: [] })).toEqual([['DB_HOST'], []])
  expect(names({ ...reads, networks: [], seesAll: false })).toEqual([[], ['DB_HOST']])
  // Every reader of the service sees its Secrets, so a missing one is really missing.
  expect(names({ ...reads, secrets: [], seesAll: false })).toEqual([['DB_PASSWORD'], []])
  expect(names({ ...reads, networks: [network({ status: 'Deleting' })] })).toEqual([
    ['DB_HOST'],
    [],
  ])
})

it('refuses names that the server would refuse', () => {
  const problems = (...names: string[]) =>
    rowProblems(
      service,
      names.map((name, index) => ({
        id: String(index),
        name,
        source: { from: 'secret', secretId: 's', key: 'k' },
      })),
      new Set(['DB_HOST']),
    )
  expect(problems('', 'DB_HOST', 'FREE')).toEqual({})
  expect(Object.keys(problems('1ST', 'A', 'A', 'LOG_LEVEL', 'DB_PASSWORD'))).toEqual([
    '0',
    '2',
    '3',
    '4',
  ])
})

it('replaces only the variables of one connection', () => {
  const rows = rowsOf(serviceConnections(service, reads).connections[0].variables)
  expect(sameVariables(rows, [...rows].reverse())).toBe(true)
  const renamed = rows.map((row) => (row.name === 'DB_HOST' ? { ...row, name: 'PGHOST' } : row))
  expect(sameVariables(rows, renamed)).toBe(false)
  const config = withVariables(service.spec.config, ['DB_HOST'], [renamed[0]], {
    connection: () => ({ id: 'net-1', name: 'shop-orders' }),
    secret: () => 'orders-app',
  })
  expect(config.connectionEnvironmentReferences).toEqual({ PGHOST: host('net-1') })
  expect(config.secretEnvironmentReferences).toEqual(
    service.spec.config.secretEnvironmentReferences,
  )
})

it('says where the variables of a service that Git owns are removed', () => {
  expect(brokenConsequence({ gitOps: null }, 1)).toMatch(/^Until it is removed, vPole refuses/)
  expect(brokenConsequence({ gitOps: null }, 1, true)).toMatch(
    /^Until then, or until it is removed, vPole refuses/,
  )
  expect(brokenConsequence({ gitOps: {} as NonNullable<WebService['gitOps']> }, 2)).toMatch(
    /^Until they are removed in Git, Git cannot apply/,
  )
})
