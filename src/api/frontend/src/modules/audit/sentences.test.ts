// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { personNames, type People } from './people'
import { actionsWithSentence, sentence, sentenceText, type Words } from './sentences'
import type { AuditChange, AuditSubject, PlatformAuditRecord } from './types'

const resourceTypes = [
  { id: 'pole/web-service', label: 'Web service', viewId: 'web-services' },
  { id: 'pole/postgresql', label: 'PostgreSQL', viewId: 'databases' },
]
const members: People = {
  items: [
    { userId: 'u-ada', email: 'ada@example.com' },
    { userId: 'u-vera', email: 'vera@example.com' },
  ],
  complete: true,
}
const subject = (type: string, name: string | null, id = name): AuditSubject => ({
  type,
  id,
  name,
  resourceGroupId: null,
})
const hidden = (type: string): AuditSubject => ({
  type,
  id: null,
  name: null,
  resourceGroupId: null,
  hidden: true,
})
const change = (field: string, before: string | null, after: string | null): AuditChange => ({
  field,
  values: { before, after },
})
const database = subject('pole/postgresql', 'orders')
const service = subject('pole/web-service', 'checkout')

const record = (
  actionId: string,
  subjects: AuditSubject[],
  changes: AuditChange[] = [],
  actor: PlatformAuditRecord['actor'] = {
    kind: 'User',
    userId: 'u-ada',
    email: 'ada@example.com',
  },
): PlatformAuditRecord => ({
  id: 'r',
  actionId,
  occurredAtUtc: '2026-12-20T10:00:00Z',
  actor,
  subjects,
  changes,
  requestContext: null,
})
const text = (shown: PlatformAuditRecord, own?: Words['own'], people = members) =>
  sentenceText(shown, { resourceTypes, own, ...personNames(people, [shown]) })

it('says the one changed field with its values and unit', () => {
  const storage = record(
    'pole/postgresql.updated',
    [database],
    [change('storage.sizeGb', '50', '100')],
  )
  expect(text(storage)).toBe('ada changed the storage of orders from 50 to 100 GiB')
  expect(text(storage, { type: 'pole/postgresql', id: 'orders' })).toBe(
    'ada changed the storage from 50 to 100 GiB',
  )
})

it.each([
  [
    [change('requests.memory', '512Mi', '2048Mi')],
    'the reserved memory of orders from 512 MiB to 2 GiB',
  ],
  [
    [change('requests.cpu', '500m', '1000m')],
    'the reserved CPU of orders from 0.5 cores to 1 core',
  ],
  [[change('storage.sizeGb', null, '20')], 'the storage of orders to 20 GiB'],
  [[{ field: 'tags', values: null }], 'the tags of orders'],
  [[change('newer.field', '1', '2')], 'the newer.field of orders from 1 to 2'],
  [[], 'orders'],
  [
    [{ field: 'tags', values: null }, change('replicas', '2', '3')],
    'orders: instances from 2 to 3, and 1 more',
  ],
])('names what changed: %j', (changes, expected) => {
  expect(text(record('pole/postgresql.updated', [database], changes))).toBe(
    `ada changed ${expected}`,
  )
})

it('says that a value was removed', () => {
  expect(
    text(record('pole/postgresql.updated', [database], [change('description', 'Orders', null)])),
  ).toBe('ada removed the description of orders')
})

it('names every kind of actor', () => {
  const by = (actor: PlatformAuditRecord['actor']) =>
    text(record('pole/web-service.redeployed', [service], [], actor)).split(' started')[0]
  const automation = { kind: 'Automation', sourceId: 's', runId: null, requestedBy: null } as const
  expect(by({ kind: 'User', userId: 'u-vera', email: null })).toBe('vera')
  expect(
    by({ kind: 'Credential', credentialType: 'pole/token', credentialId: 'c', name: 'ci-release' }),
  ).toBe('Token ci-release')
  expect(by({ ...automation, sourceType: 'pole/gitops-source' })).toBe('GitOps')
  expect(by({ ...automation, sourceType: 'pole/source-build-configuration' })).toBe(
    'A source build',
  )
  expect(by({ ...automation, sourceType: 'pole/newer-robot' })).toBe('Newer robot')
  expect(by({ kind: 'System', component: 'seaweedfs' })).toBe('vPole')
})

it('shows a hidden resource without a name and never as a link', () => {
  const connected = record('pole/resource-connection.created', [
    hidden('pole/web-service'),
    database,
    subject('pole/resource-connection', 'data'),
  ])
  expect(text(connected)).toBe('ada connected a resource that you cannot see to orders')
  expect(text(connected, { type: 'pole/postgresql', id: 'orders' })).toBe(
    'ada connected a resource that you cannot see',
  )
  const linked = sentence(connected, { resourceTypes, ...personNames(members, []) }).filter(
    (part) => typeof part !== 'string',
  )
  expect(linked).toEqual([{ subject: database, name: 'orders' }])
})

it('says that a resource is connected to itself', () => {
  expect(
    text(
      record('pole/resource-connection.created', [
        service,
        subject('pole/resource-connection', 'loop'),
      ]),
    ),
  ).toBe('ada connected checkout to itself')
})

it('names the person of a private access grant only when a member has the recorded ID', () => {
  const grant = (user: string) =>
    record(
      'pole/private-access-grant.created',
      [subject('pole/postgresql', 'orders'), subject('pole/private-access-grant', 'orders:5432')],
      [change('user', null, user)],
    )
  expect(text(grant('u-vera'))).toBe('ada gave vera@example.com private access to orders')
  expect(text(grant('u-gone'))).toBe('ada gave private access to orders')
})

it.each([
  [
    'a new action',
    'pole/web-service.canary-started',
    [service],
    'ada: “Canary started”, web service checkout',
  ],
  [
    'a new type',
    'pole/queue.created',
    [subject('pole/queue', 'jobs')],
    'ada: “Created”, queue jobs',
  ],
  [
    'a hidden resource',
    'pole/x.y',
    [hidden('pole/web-service')],
    'ada: “Y”, web service that you cannot see',
  ],
  ['no resource', 'pole/x.y', [], 'ada: “Y”'],
  ['an action named like a property of objects', 'constructor', [], 'ada: “constructor”'],
])('keeps %s readable', (_, actionId, subjects, expected) => {
  expect(text(record(actionId, subjects))).toBe(expected)
})

it('falls back when a record does not hold what its sentence needs', () => {
  expect(text(record('pole/web-service.hostname-added', [service]))).toBe(
    'ada: “Hostname added”, web service checkout',
  )
})

it('never shows the ID of a cluster as the name of a deployment', () => {
  const retried = (name: string) =>
    text(record('pole/resource-deployment.retried', [subject('pole/resource-deployment', name)]))
  expect(retried('507f1f77bcf86cd799439018')).toBe('ada: “Retried”, deployment')
  expect(retried('checkout')).toBe('ada repeated the deployment of checkout')
})

it('makes a sentence for every action, whatever the record holds', () => {
  for (const action of actionsWithSentence)
    for (const subjects of [[], [service], [hidden('pole/secret'), service, database]]) {
      const shown = text(record(action, subjects, [change('role', null, 'Owner')]))
      expect(shown, action).toMatch(/^ada\S* ?\S/)
      expect(shown, action).not.toMatch(/[{}[\]]|undefined|null/)
    }
})

it('names the storage limit of a tenant', () => {
  const limit = record(
    'pole/tenant-quota.updated',
    [subject('pole/tenant', 'Alpha')],
    [change('limits.storageGb', '50', '100')],
  )
  expect(text(limit)).toContain('changed the limits of Alpha: storage from 50 to 100 GiB')
})

it.each([
  [['Unknown', 'Supported'], [null, 'false'], 'confirmed network isolation of the cluster'],
  [
    ['Supported', 'Supported'],
    ['false', 'true'],
    'confirmed that network isolation of the cluster works from the start of a pod',
  ],
  [
    ['Supported', 'Supported'],
    ['true', 'false'],
    'withdrew the confirmation that network isolation of the cluster works from the start of a pod',
  ],
  [['Supported', 'Supported'], ['true', 'true'], 'confirmed network isolation of the cluster'],
  [
    ['Supported', 'Unsupported'],
    ['true', 'false'],
    'changed the network isolation of the cluster: does not work',
  ],
])(
  'says what an administrator attested about network policies: %j %j',
  (enforcement, start, expected) => {
    const attested = record(
      'pole/deployment-target.network-policy-attested',
      [subject('pole/deployment-target', 'Main')],
      [
        change('networkPolicy.enforcement', enforcement[0], enforcement[1]),
        change('networkPolicy.enforcedFromPodStart', start[0], start[1]),
      ],
    )
    expect(text(attested)).toBe(`ada ${expected}`)
  },
)
