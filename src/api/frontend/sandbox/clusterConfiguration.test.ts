// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { readFileSync } from 'node:fs'
import { expect, it } from 'vitest'
import { addressesInput, addressesOf, clusterUpdate } from '../src/modules/cluster/model'
import type { Cluster, NetworkDestination, NetworkSource } from '../src/modules/cluster/types'
import { readyCluster } from '../src/test/platformCluster'

interface Variant {
  properties: Record<string, { enum?: string[] }>
}
const { schemas } = (
  JSON.parse(readFileSync(new URL('../ui-tests/openapi.json', import.meta.url), 'utf8')) as {
    components: { schemas: Record<string, Variant & { anyOf?: { $ref: string }[] }> }
  }
).components
/** Each kind of an address in the API, with the names of its fields. */
const kinds = (name: string) =>
  Object.fromEntries(
    schemas[name].anyOf!.map(({ $ref }) => {
      const { properties } = schemas[$ref.split('/').at(-1)!]
      return [properties.kind.enum![0], Object.keys(properties).sort()]
    }),
  )
const fields = (entries: Record<string, object>) =>
  Object.fromEntries(
    Object.entries(entries).map(([kind, entry]) => [kind, Object.keys(entry).sort()]),
  )

// A write replaces the whole configuration. A lost entry would cut running resources off from backups or telemetry.
const sources: Record<string, NetworkSource> = {
  Pod: { kind: 'Pod', namespace: 'operators', podLabels: { app: 'operator' } },
  Cidr: { kind: 'Cidr', cidr: '192.0.2.0/24' },
}
const destinations: Record<string, NetworkDestination> = {
  Pod: { kind: 'Pod', namespace: 'telemetry', podLabels: { app: 'collector' }, ports: [4317] },
  Cidr: { kind: 'Cidr', cidrs: ['198.51.100.7/32'], ports: [443, 9000] },
}

it('covers every kind of source and destination that the API has', () => {
  expect(fields(sources)).toEqual(kinds('DeploymentTargetNetworkSourceRequestBody'))
  expect(fields(destinations)).toEqual(kinds('DeploymentTargetNetworkDestinationRequestBody'))
})

it.each([
  ['a pause', { acceptsWorkloads: false }],
  ['a connection that is turned on', { enabled: true }],
  ['other public addresses', { addresses: addressesInput(addressesOf(readyCluster))! }],
])('keeps every source and destination with %s', (_, changes) => {
  const cluster: Cluster = {
    ...readyCluster,
    workloadConfiguration: {
      ...readyCluster.workloadConfiguration,
      networkSources: { entries: sources },
      networkDestinations: { entries: destinations },
    },
  }
  const { networkSources, networkDestinations } = clusterUpdate(
    cluster,
    changes,
  ).workloadConfiguration
  expect(networkSources.entries).toMatchObject(sources)
  expect(networkDestinations.entries).toEqual(destinations)
})
