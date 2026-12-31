// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import type { ConnectionReads, VariableRow, VariableSource } from '../connections/model'
import {
  droppedVariables,
  functionConnections,
  hasConfiguration,
  rowProblems,
  secretUse,
  specWith,
  withVariables,
  withoutVariables,
} from './functionConnections'
import type { FunctionRelease, ReleaseStatus } from './types'

const configuration = {
  environmentVariables: { LOG_LEVEL: 'info', DB_HOST: 'orders-db.pole.svc', OTHER: 'orders-db' },
  secretReferences: {
    DB_PASSWORD: { secretId: 'sec-1', secret: 'orders-app', key: 'password' },
    TOKEN: { secretId: 'sec-2', secret: 'api-key', key: 'token' },
  },
}
const without = { environmentVariables: configuration.environmentVariables, secretReferences: {} }
const release = (
  number: number,
  variables: FunctionRelease['spec']['configuration'] = configuration,
  status: ReleaseStatus = { type: 'active', readyAtUtc: '2026-11-01T09:00:00Z' },
): FunctionRelease => ({
  id: `release-${number}`,
  revisionNumber: number,
  createdAtUtc: '2026-11-01T09:00:00Z',
  status,
  spec: {
    image: {
      server: 'registry.example.com',
      name: 'shop/jobs',
      tag: '1.0.0',
      digest: null,
      reference: 'registry.example.com/shop/jobs:1.0.0',
    },
    configuration: variables,
    resources: {
      requests: { cpuMillis: 100, memoryMi: 128 },
      limits: { cpuMillis: 500, memoryMi: 512 },
    },
    scaling: {
      minInstances: 0,
      maxInstances: 5,
      targetConcurrencyPerInstance: 4,
      maxConcurrencyPerInstance: 8,
      scaleDownDelaySeconds: 60,
      activationTimeoutSeconds: 30,
    },
    handlers: [
      {
        name: 'create',
        maxConcurrencyPerInstance: 8,
        trigger: {
          type: 'http',
          triggerId: 'trigger-create',
          route: 'orders',
          methods: ['POST'],
          exposure: 'Public',
        },
      },
    ],
    internetAccess: false,
  },
})
const starting: ReleaseStatus = { type: 'provisioning', startFailures: null }
const failed: ReleaseStatus = {
  type: 'failed',
  failure: { code: 'readiness', message: '', reason: null },
}

it('shows the variables from secrets, and those that are exactly the host', () => {
  const reads = {
    networks: [
      {
        id: 'net-1',
        name: 'jobs-orders',
        destinationResourceId: 'pg-1',
        destinationResourceType: 'pole/postgresql',
        status: 'Applied',
        targets: [{ host: 'orders-db.pole.svc', port: 5432 }],
      },
    ],
    secrets: [
      {
        secret: {
          id: 'sec-1',
          name: 'orders-app',
          managedBy: { resourceType: 'pole/postgresql', resourceId: 'pg-1' },
        },
        binding: {},
      },
    ],
    names: new Map([['pg-1', 'orders-db']]),
    seesAll: true,
  } as unknown as ConnectionReads
  const { connections, broken } = functionConnections(release(1), reads)
  expect(
    connections.map(({ name, variables, copied }) => [name, variables.length, copied]),
  ).toEqual([['orders-db', 1, ['DB_HOST']]])
  // Nobody may read this secret any more, so the server refuses every change.
  expect(broken.map(({ name }) => name)).toEqual(['TOKEN'])
})

it.each([
  ['newest', release(2), release(1)],
  ['newest', release(2, configuration, starting), release(1, without)],
  ['starting', release(2, without, starting), release(1)],
  ['live', release(2, without, failed), release(1)],
  ['none', release(2, without, starting), release(1, without)],
  // Nothing is live, so nothing needs the access.
  ['none', release(2, without, failed), null],
] as const)('says who still reads a secret: %s', (use, newest, live) => {
  expect(secretUse(newest, live, ['sec-1'])).toBe(use)
})

const secretKey = (secretId: string, key: string): VariableSource => ({
  from: 'secret',
  secretId,
  key,
})
const host: VariableSource = { from: 'network', endpointId: 'postgres', value: 'Host' }
const row = (name: string, source: VariableSource): VariableRow => ({ id: name, name, source })

it('replaces the variables of one connection, and sends everything else as it was', () => {
  const wanted = withVariables(
    release(1),
    ['DB_PASSWORD'],
    [row(' PGPASSWORD ', secretKey('sec-1', 'password')), row('PGHOST', host)],
    { copyOf: () => 'new-host', secretName: () => 'orders-app' },
  )
  expect(wanted).toEqual({
    environmentVariables: { ...configuration.environmentVariables, PGHOST: 'new-host' },
    secretReferences: {
      TOKEN: { secret: 'api-key', key: 'token' },
      PGPASSWORD: { secret: 'orders-app', key: 'password' },
    },
  })
  const { image, handlers, scaling } = specWith(release(1), wanted)
  expect(image).toEqual({ server: 'registry.example.com', name: 'shop/jobs', tag: '1.0.0' })
  expect(handlers).toHaveLength(1)
  expect(scaling).toEqual(release(1).spec.scaling)
})

it('knows a release that has the variables already, in any order', () => {
  const { DB_PASSWORD, TOKEN } = withoutVariables(release(1), []).secretReferences
  const same = {
    environmentVariables: { OTHER: 'orders-db', DB_HOST: 'orders-db.pole.svc', LOG_LEVEL: 'info' },
    secretReferences: { TOKEN, DB_PASSWORD },
  }
  expect(hasConfiguration(release(1), same)).toBe(true)
  expect(hasConfiguration(release(1), withoutVariables(release(1), ['TOKEN']))).toBe(false)
  // A variable of a deleted secret cannot be written, so the release still has it.
  const gone = release(1, {
    ...configuration,
    secretReferences: {
      ...configuration.secretReferences,
      GONE: { secretId: 'sec-3', secret: null, key: 'k' },
    },
  })
  expect(hasConfiguration(gone, withoutVariables(gone, []))).toBe(false)
})

it('names the variables that a save would drop, except those that may go', () => {
  const gone = release(1, {
    ...configuration,
    secretReferences: {
      ...configuration.secretReferences,
      GONE: { secretId: 'sec-3', secret: null, key: 'k' },
    },
  })
  expect(droppedVariables(release(1), [])).toEqual([])
  expect(droppedVariables(gone, ['DB_PASSWORD'])).toEqual(['GONE'])
  expect(droppedVariables(gone, ['GONE'])).toEqual([])
})

it('refuses the names that the server would refuse', () => {
  const problems = (...rows: VariableRow[]) =>
    Object.keys(rowProblems(release(1), rows, new Set(['DB_PASSWORD']), () => 'orders-db.pole.svc'))
  const password = secretKey('sec-1', 'password')
  expect(problems(row('DB_PASSWORD', password), row('db_port', host), row('', host))).toEqual([])
  expect(
    problems(
      row('1ST', host),
      row('ASPNETCORE_URLS', host),
      // Taken by a plain variable, and by one from a secret in other letters.
      row('LOG_LEVEL', host),
      row('log_level', password),
      row('token', host),
    ),
  ).toEqual(['1ST', 'ASPNETCORE_URLS', 'LOG_LEVEL', 'log_level', 'token'])
  // The variable has this value already.
  expect(problems(row('DB_HOST', host))).toEqual([])
  // Two fields never share a name, also when the release has one of the two values.
  expect(problems(row('TOKEN', secretKey('sec-2', 'token')), row('TOKEN', password))).toHaveLength(
    1,
  )
  expect(problems(row('NEW', password), row('new', host))).toEqual(['new'])
  // Two plain variables may differ only in capital letters.
  expect(problems(row('log_level', host))).toEqual([])
})
