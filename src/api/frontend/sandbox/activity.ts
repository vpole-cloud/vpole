// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AuditRecord, AuditSubject, PlatformAuditRecord } from '../src/modules/audit/types'
import { alpha } from '../ui-tests/support/world'
import type { SandboxResources } from './resources'

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

const ada: AuditRecord['actor'] = { kind: 'User', userId: 'user-ada', email: 'ada@example.com' }
const vera: AuditRecord['actor'] = { kind: 'User', userId: 'user-vera', email: 'vera@example.com' }

const office: AuditRecord['requestContext'] = {
  clientAddress: '198.51.100.24',
  userAgent: 'Mozilla/5.0 (X11; Linux x86_64; rv:146.0) Gecko/20100101 Firefox/146.0',
  sessionId: '5b0c6c1e-7c53-4a0f-9a0e-6f1f7f0b2a11',
  network: {
    attributes: [
      { name: 'countryCode', value: 'UA', source: 0 },
      { name: 'country', value: 'Ukraine', source: 0 },
      { name: 'city', value: 'Kyiv', source: 0 },
      { name: 'asn', value: 'AS64500', source: 0 },
      { name: 'asName', value: 'Example Net', source: 0 },
    ],
    sources: [
      {
        provider: 'Example GeoIP',
        database: 'City',
        builtAtUtc: '2026-12-01T00:00:00Z',
        attribution: 'Example GeoIP',
        attributionUrl: 'https://geoip.example.com',
      },
    ],
  },
}

type Named = { id: string; name: string; resourceGroupId?: string }
const subject = (type: string, item: Named): AuditSubject => ({
  type,
  id: item.id,
  name: item.name,
  resourceGroupId: item.resourceGroupId ?? null,
})
const hidden = (type: string): AuditSubject => ({
  type,
  id: null,
  name: null,
  resourceGroupId: null,
  hidden: true,
})
const set = (field: string, before: string | null, after: string | null) => ({
  field,
  values: { before, after },
})

const platformRecord = (
  id: string,
  minutes: number,
  actionId: string,
  actor: AuditRecord['actor'],
  subjects: AuditSubject[],
  changes: Partial<PlatformAuditRecord> = {},
): PlatformAuditRecord => ({
  id: `audit-${id}`,
  actionId,
  occurredAtUtc: minutesAgo(minutes),
  actor,
  subjects,
  changes: [],
  requestContext: actor.kind === 'User' || actor.kind === 'Credential' ? office : null,
  ...changes,
})
const record = (
  id: string,
  minutes: number,
  actionId: string,
  actor: AuditRecord['actor'],
  subjects: AuditSubject[],
  { visibility = 'ResourceReaders', ...changes }: Partial<AuditRecord> = {},
): AuditRecord => ({
  ...platformRecord(id, minutes, actionId, actor, subjects, changes),
  visibility,
})

/** The history of Alpha: every kind of actor, a deleted resource and actions without a sentence. */
export function tenantActivity(resources: SandboxResources): AuditRecord[] {
  const [checkout, , storefront] = resources.services
  const [orders] = resources.postgres
  const [shopJobs] = resources.functions
  if (!checkout || !storefront || !orders || !shopJobs) return []
  const service = (item: Named) => subject('pole/web-service', item)
  const database = subject('pole/postgresql', orders)
  const gitOps: AuditRecord['actor'] = {
    kind: 'Automation',
    sourceType: 'pole/gitops-source',
    sourceId: resources.gitOps[0].source.id,
    runId: 'run-6',
    requestedBy: null,
  }
  const day = 24 * 60
  const recent = [
    record('storage', 12, 'pole/postgresql.updated', ada, [database], {
      changes: [set('storage.sizeGb', '50', '100'), { field: 'tags', values: null }],
    }),
    record('instances', 34, 'pole/web-service.updated', gitOps, [service(checkout)], {
      changes: [set('replicas', '2', '3')],
    }),
    record(
      'function',
      41,
      'pole/function-app.updated',
      ada,
      [subject('pole/function-app', shopJobs)],
      {
        changes: [set('image.tag', '1.3.0', '1.4.0')],
      },
    ),
    record('connection-string', 58, 'pole/postgresql.connection-string-read', vera, [database], {
      visibility: 'Administrators',
    }),
    record(
      'access',
      75,
      'pole/private-access-grant.created',
      ada,
      [database, subject('pole/private-access-grant', { id: 'grant-1', name: 'postgresql' })],
      {
        visibility: 'Administrators',
        changes: [
          set('user', null, 'user-vera'),
          set('endpoint', null, 'postgresql'),
          set('expiresAt', null, minutesAgo(-day)),
        ],
      },
    ),
    record(
      'image',
      95,
      'pole/web-service.image-tag-changed',
      {
        kind: 'Credential',
        credentialType: 'pole/web-service-deployment-token',
        credentialId: 'token-ci',
        name: 'ci-release',
      },
      [service(storefront)],
      { changes: [set('image.tag', '2.8.0', '2.8.1')] },
    ),
    record(
      'connected',
      110,
      'pole/resource-connection.created',
      ada,
      [
        service(checkout),
        database,
        subject('pole/resource-connection', { id: 'connection-1', name: 'checkout-data' }),
      ],
      { changes: [set('protocol', null, 'TCP')] },
    ),
    record(
      'roles',
      day,
      'pole/tenant-member.role-changed',
      ada,
      [subject('pole/tenant-member', { id: 'm-linus', name: 'linus@example.com' })],
      {
        visibility: 'Administrators',
        changes: [set('resourceGroupRoles', null, `${resources.groups[0].id}: Member`)],
      },
    ),
    record('deletion', day + 80, 'pole/redis.deletion-requested', vera, [
      subject('pole/redis', { id: 'rd-gone', name: 'sessions-old' }),
    ]),
    record('unknown', day + 130, 'pole/web-service.canary-started', ada, [service(checkout)], {
      changes: [set('canary.weight', '0', '10')],
    }),
    record(
      'purged',
      day + 300,
      'pole/seaweedfs-bucket.purged',
      { kind: 'System', component: 'seaweedfs' },
      [subject('pole/seaweedfs-bucket', { id: 'bucket-gone', name: 'old-media' })],
    ),
  ]
  const older = Array.from({ length: 60 }, (_, index) =>
    record(
      `older-${index}`,
      2 * day + index * 400,
      'pole/web-service.updated',
      index % 3 ? ada : vera,
      [service(index % 2 ? checkout : storefront)],
      { changes: [set('replicas', String(2 + (index % 3)), String(3 - (index % 3 ? 1 : 0)))] },
    ),
  )
  return [...recent, ...older]
}

/**
 * The history on the page of one resource. Everybody but an administrator cannot see the group of the service
 * that was connected to it, and gets no administrator records and no request details.
 */
export function resourceActivity(
  item: AuditSubject,
  administrator: boolean,
  { services }: SandboxResources,
): AuditRecord[] {
  const day = 24 * 60
  const connected = services[0]
    ? [
        record('own-connection', day, 'pole/resource-connection.created', ada, [
          administrator ? subject('pole/web-service', services[0]) : hidden('pole/web-service'),
          item,
          // A connection belongs to the groups of both its ends.
          administrator
            ? subject('pole/resource-connection', { id: 'connection-2', name: 'data' })
            : hidden('pole/resource-connection'),
        ]),
      ]
    : []
  const ofDatabase = item.type === 'pole/postgresql'
  const records = [
    record('own-update', 40, `${item.type}.updated`, ada, [item], {
      changes: [
        ...(ofDatabase ? [set('storage.sizeGb', '50', '100')] : []),
        { field: 'tags', values: null },
      ],
    }),
    ...(ofDatabase && administrator
      ? [
          record('own-read', 90, 'pole/postgresql.connection-string-read', vera, [item], {
            visibility: 'Administrators' as const,
          }),
        ]
      : []),
    ...connected,
    record('own-creation', 6 * day, `${item.type}.created`, ada, [item]),
  ]
  return administrator ? records : records.map((shown) => ({ ...shown, requestContext: null }))
}

/** What administrators did to the installation. */
export function platformActivity(): PlatformAuditRecord[] {
  const tenant = subject('pole/tenant', alpha)
  const cluster = subject('pole/deployment-target', { id: 'target-a', name: 'Primary cluster' })
  const day = 24 * 60
  return [
    platformRecord(
      'platform-owner',
      25,
      'pole/tenant.owner-recovered',
      ada,
      [tenant, subject('pole/tenant-invitation', { id: 'invitation', name: 'oleh@example.com' })],
      {
        changes: [
          set('reason', null, 'The only owner left the company, ticket 412'),
          set('role', null, 'Owner'),
        ],
      },
    ),
    platformRecord('platform-quota', 105, 'pole/tenant-quota.updated', ada, [tenant], {
      changes: [set('limits.cpuMillis', '4000', '8000')],
    }),
    platformRecord('platform-tenant', 3 * day, 'pole/tenant.created', ada, [tenant], {
      changes: [set('name', null, alpha.name)],
    }),
    platformRecord(
      'platform-network',
      10 * day,
      'pole/deployment-target.network-policy-attested',
      vera,
      [cluster],
      {
        changes: [set('networkPolicy.enforcement', 'Unknown', 'Supported')],
      },
    ),
    platformRecord(
      'platform-credentials',
      10 * day + 5,
      'pole/deployment-target.credentials-rotated',
      vera,
      [cluster],
    ),
    platformRecord(
      'platform-profile',
      50 * day,
      'pole/compute-profile.created',
      { kind: 'System', component: 'compute-profiles' },
      [subject('pole/compute-profile', { id: 'small', name: 'Small' })],
    ),
  ]
}
