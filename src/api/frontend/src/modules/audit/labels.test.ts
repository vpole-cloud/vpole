// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import {
  actionLabel,
  actorLabel,
  changeLabel,
  networkOwnerLabel,
  networkPlaceLabel,
  networkSourceLabel,
  networkSourceUrl,
  resourceTypeLabel,
} from './labels'
import type { AuditNetwork, AuditNetworkAttribute, AuditNetworkSource } from './types'

const types = [{ id: 'pole/web-service-deployment-token', label: 'Deployment token', viewId: 'x' }]

it('reads action IDs and keeps unknown ones visible', () => {
  expect(actionLabel('pole/web-service.deployment-token-created')).toBe('Deployment token created')
  expect(actionLabel('unknown')).toBe('unknown')
})

it('names every actor kind', () => {
  expect(actorLabel({ kind: 'User', userId: 'u1', email: null }, types)).toBe('u1')
  expect(
    actorLabel(
      {
        kind: 'Credential',
        credentialType: 'pole/web-service-deployment-token',
        credentialId: 't1',
        name: 'ci',
      },
      types,
    ),
  ).toBe('ci (Deployment token)')
  expect(
    actorLabel(
      {
        kind: 'Automation',
        sourceType: 'pole/source-build-configuration',
        sourceId: 'b1',
        runId: null,
        requestedBy: { userId: 'u2', email: 'dev@example.test' },
      },
      types,
    ),
  ).toBe('source build b1, requested by dev@example.test')
  expect(actorLabel({ kind: 'System', component: 'pole/retention' }, types)).toBe(
    'vPole (pole/retention)',
  )
})

it('describes changes with and without recorded values', () => {
  expect(changeLabel({ field: 'secrets', values: null })).toBe('secrets changed')
  expect(changeLabel({ field: 'hostname', values: { before: null, after: 'a.example' } })).toBe(
    'hostname set to a.example',
  )
  expect(changeLabel({ field: 'hostname', values: { before: 'a.example', after: null } })).toBe(
    'hostname removed (was a.example)',
  )
  expect(changeLabel({ field: 'replicas', values: { before: '1', after: '2' } })).toBe(
    'replicas: 1 → 2',
  )
})

it('names a deployment subject by its target', () => {
  expect(resourceTypeLabel('pole/resource-deployment', types)).toBe('deployment target')
  expect(resourceTypeLabel('pole/tenant-invitation', types)).toBe('invitation')
  expect(resourceTypeLabel('pole/unregistered', types)).toBe('pole/unregistered')
})

it('names platform subjects that have no console resource type', () => {
  expect(resourceTypeLabel('pole/compute-profile', types)).toBe('compute profile')
  expect(resourceTypeLabel('pole/deployment-target', types)).toBe('deployment target')
  expect(resourceTypeLabel('pole/tenant', types)).toBe('tenant')
  expect(actionLabel('pole/deployment-target.network-policy-attested')).toBe(
    'Network policy attested',
  )
})

const network = (
  attributes: Partial<Record<AuditNetworkAttribute['name'], string>>,
): AuditNetwork => ({
  attributes: Object.entries(attributes).map(([name, value]) => ({
    name: name as AuditNetworkAttribute['name'],
    value: value!,
    source: 0,
  })),
  sources: [],
})

it('describes where a network is and who holds it from whatever is known', () => {
  expect(
    networkPlaceLabel(network({ city: 'Lviv', region: 'Lviv Oblast', country: 'Ukraine' })),
  ).toBe('Lviv, Lviv Oblast, Ukraine')
  expect(networkPlaceLabel(network({ countryCode: 'UA' }))).toBe('UA')
  expect(networkPlaceLabel(network({ asn: 'AS1' }))).toBeNull()
  expect(networkOwnerLabel(network({ asn: 'AS1', asName: 'Net', asDomain: 'net.example' }))).toBe(
    'AS1 Net (net.example)',
  )
  expect(networkOwnerLabel(network({ asDomain: 'net.example' }))).toBe('net.example')
  expect(networkOwnerLabel(network({ city: 'Lviv' }))).toBeNull()
})

it('credits a source by its attribution and links only to web pages', () => {
  const source: AuditNetworkSource = {
    provider: 'DB-IP',
    database: 'DBIP-City-Lite',
    builtAtUtc: '2026-12-01T00:00:00Z',
    attribution: null,
    attributionUrl: 'https://db-ip.com',
  }
  expect(networkSourceLabel(source)).toBe('DB-IP')
  expect(networkSourceLabel({ ...source, attribution: 'IP Geolocation by DB-IP' })).toBe(
    'IP Geolocation by DB-IP',
  )
  expect(networkSourceUrl(source)).toBe('https://db-ip.com')
  expect(networkSourceUrl({ ...source, attributionUrl: 'javascript:alert(1)' })).toBeNull()
  expect(networkSourceUrl({ ...source, attributionUrl: null })).toBeNull()
})
