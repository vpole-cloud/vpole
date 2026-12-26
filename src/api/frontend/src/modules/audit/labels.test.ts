// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import {
  actionLabel,
  networkOwnerLabel,
  networkPlaceLabel,
  networkSourceLabel,
  networkSourceUrl,
  resourceTypeLabel,
  typeHeading,
  typeInSentence,
} from './labels'
import type { AuditNetwork, AuditNetworkAttribute, AuditNetworkSource } from './types'

const types = [{ id: 'pole/web-service-deployment-token', label: 'Deployment token', viewId: 'x' }]

it('reads action IDs and keeps unknown ones visible', () => {
  expect(actionLabel('pole/web-service.deployment-token-created')).toBe('Deployment token created')
  expect(actionLabel('unknown')).toBe('unknown')
})

it('names types with and without a console module, and new ones after their ID', () => {
  expect(resourceTypeLabel('pole/resource-deployment', types)).toBe('deployment')
  expect(resourceTypeLabel('pole/tenant-invitation', types)).toBe('invitation')
  expect(resourceTypeLabel('pole/backup-policy', types)).toBe('backup policy')
  expect(typeHeading('pole/backup-policy', types)).toBe('Backup policy')
})

it('writes a type inside a sentence in small letters, but not a proper name', () => {
  const registered = ['Web service', 'Redis', 'PostgreSQL', 'GitOps source'].map((label) => ({
    id: label,
    label,
    viewId: 'x',
  }))
  expect(registered.map(({ id }) => typeInSentence(id, registered))).toEqual([
    'web service',
    'Redis',
    'PostgreSQL',
    'GitOps source',
  ])
})

it('names platform subjects that have no console resource type', () => {
  expect(resourceTypeLabel('pole/compute-profile', types)).toBe('compute profile')
  expect(resourceTypeLabel('pole/deployment-target', types)).toBe('cluster')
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
