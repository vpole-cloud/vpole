// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import type { ConsumerSecretBinding } from '../secrets/types'
import {
  connectedResources,
  connectionNameOf,
  connectionState,
  offeredValues,
  secretType,
  variablePrefix,
  type ConnectedResource,
} from './model'
import type { ResourceConnection } from './types'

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

it('lists each secret once, with all variables that read it', () => {
  const variable = (name: string, secretId: string) => ({
    name,
    referenceId: secretId,
    source: { from: 'secret' as const, secretId, key: name },
  })
  const { connections } = connectedResources(
    [variable('TOKEN', 'sec-2'), variable('DB_USER', 'sec-1'), variable('DB_PASSWORD', 'sec-1')],
    {
      // Two endpoints of one database, with one password for both.
      networks: [network(), network({ id: 'net-2', endpointId: 'replica' })],
      secrets: [secret(), secret({ id: 'sec-2', name: 'api-key', managedBy: null })],
      names: new Map([['pg-1', 'orders']]),
      seesAll: true,
    },
  )
  expect(
    connections.map(({ name, networks, secrets, variables }) => [
      name,
      networks.length,
      secrets.length,
      variables.map((item) => item.name),
    ]),
  ).toEqual([
    ['api-key', 0, 1, ['TOKEN']],
    ['orders', 2, 1, ['DB_PASSWORD', 'DB_USER']],
  ])
})

const target = { phase: 'Apply' as const, status: 'Applied', host: 'h', port: 1, failureCode: null }
const connection = (changes: Partial<ConnectedResource> = {}): ConnectedResource => ({
  id: 'pg-1',
  type: 'pole/postgresql',
  name: 'orders',
  networks: [network()],
  secrets: [secret()],
  variables: [],
  ...changes,
})
it.each<[string, Partial<ConnectedResource>]>([
  ['Connected', {}],
  ['Connected', { type: 'pole/redis', secrets: [] }],
  ['Disconnecting', { networks: [network({ status: 'Deleting' })] }],
  // Its policies are closed, so every target is settled.
  [
    'Suspended',
    {
      networks: [
        network({
          status: 'Suspended',
          targets: [{ ...target, phase: 'Cleanup', status: 'Completed' }],
        }),
      ],
    },
  ],
  ['Not complete', { networks: [] }],
  ['Not complete', { secrets: [] }],
  ['Connecting', { networks: [network({ targets: [] })] }],
  ['Connecting', { networks: [network({ targets: [{ ...target, status: 'Pending' }] })] }],
  ['Not connected', { networks: [network({ targets: [{ ...target, status: 'Failed' }] })] }],
  ['Connecting', { secrets: [secret({}, {}, null)] }],
  ['Connecting', { secrets: [secret({}, {}, { appliedVersion: 1 })] }],
  ['Not connected', { secrets: [secret({}, {}, { health: 'Failed' })] }],
  ['Waits for values', { secrets: [secret({ missingValueKeys: ['password'] })] }],
])('is "%s" for %j', (label, changes) => {
  expect(connectionState(connection(changes), { noun: 'service' }).label).toBe(label)
})

it('suggests short names, and the name of the resource when they are taken', () => {
  const endpoint = {
    id: 'postgres',
    configuration: [{ key: 'database', displayName: 'Database', value: 'postgres' }],
  } as Parameters<typeof offeredValues>[1]
  const credentials = [{ id: 'sec-1', name: 'orders-app', keyNames: ['password', 'username'] }]
  const resource = { type: 'pole/postgresql', name: '2nd orders' }
  const names = (prefix?: string) =>
    offeredValues(resource, endpoint, credentials, prefix).map(({ name }) => name)
  expect(names()).toEqual(['DB_HOST', 'DB_PORT', 'DB_NAME', 'DB_USER', 'DB_PASSWORD'])
  expect(names(variablePrefix(resource.name))[0]).toBe('_2ND_ORDERS_HOST')
  expect(
    offeredValues({ type: secretType, name: 'keys' }, undefined, [
      { id: 's', name: 'keys', keyNames: ['API_KEY'] },
    ]).map(({ name }) => name),
  ).toEqual(['API_KEY'])
})

it('names a connection after both ends', () => {
  expect(connectionNameOf('Shop', 'orders.db')).toBe('shop-orders-db')
  // Both names have 30 characters, and so has the limit of the server.
  const long = 'payments-gateway-of-the-region'
  const names = ['orders-database-of-the-shop-eu', 'orders-database-of-the-shop-us'].map((name) =>
    connectionNameOf(long, name),
  )
  expect(names[0]).toMatch(/^payments-gat-orders-datab-[a-z0-9]{4}$/)
  expect(names[1]).toMatch(/^payments-gat-orders-datab-[a-z0-9]{4}$/)
  expect(names[0]).not.toBe(names[1])
  expect(names.every((name) => name.length <= 30)).toBe(true)
  expect(connectionNameOf('1', '2')).toBe('connection')
})

it.each([
  [null, 'The resource is restored. vPole opens the connection again by itself.'],
  [
    { sourceRestorableUntilUtc: null, destinationRestorableUntilUtc: null },
    'The resource is restored. vPole opens the connection again by itself.',
  ],
  [
    {
      sourceRestorableUntilUtc: '2027-01-09T10:00:00Z',
      destinationRestorableUntilUtc: '2027-01-06T10:00:00Z',
    },
    'until 6 January 2027',
  ],
])('says until when a suspended connection can come back: %j', (suspension, text) => {
  const suspended = connection({ networks: [network({ status: 'Suspended', suspension })] })
  expect(connectionState(suspended, { noun: 'service' }).detail).toContain(text)
})
