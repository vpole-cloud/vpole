// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export interface UserAuditActor {
  kind?: 'User'
  userId: string
  email: string | null
}

export type AuditActor =
  | (UserAuditActor & { kind: 'User' })
  | { kind: 'Credential'; credentialType: string; credentialId: string; name: string }
  | {
      kind: 'Automation'
      sourceType: string
      sourceId: string
      runId: string | null
      requestedBy: UserAuditActor | null
    }
  | { kind: 'System'; component: string }

export type AuditActorKind = AuditActor['kind']

/**
 * A resource the record describes. A subject in a group the reader cannot see is `hidden`: it keeps its
 * type and has no ID, name or group.
 */
export interface AuditSubject {
  type: string
  id: string | null
  name: string | null
  resourceGroupId: string | null
  hidden?: boolean
}

export interface AuditChange {
  field: string
  values: { before: string | null; after: string | null } | null
}

/** One of the closed set of network attributes and the index of the source that supplied it. */
export interface AuditNetworkAttribute {
  name:
    'continentCode' | 'countryCode' | 'country' | 'region' | 'city' | 'asn' | 'asName' | 'asDomain'
  value: string
  source: number
}

/** An operator IP database that supplied attributes, and the credit its licence asks for. */
export interface AuditNetworkSource {
  provider: string
  database: string
  builtAtUtc: string
  attribution: string | null
  attributionUrl: string | null
}

export interface AuditNetwork {
  attributes: AuditNetworkAttribute[]
  sources: AuditNetworkSource[]
}

/**
 * Where a user's or credential's request came from. Null for other actors, for records written
 * while recording was off, and for readers who may not see it (tenant Viewers and Members).
 */
export interface AuditRequestContext {
  clientAddress: string | null
  userAgent: string | null
  sessionId: string | null
  network: AuditNetwork | null
}

/** A platform operation vPole accepted. It does not say whether the change has been applied. */
export interface PlatformAuditRecord {
  id: string
  actionId: string
  occurredAtUtc: string
  actor: AuditActor
  subjects: AuditSubject[]
  changes: AuditChange[]
  requestContext: AuditRequestContext | null
}

/** A tenant change vPole accepted. It does not say whether the change has been applied. */
export interface AuditRecord extends PlatformAuditRecord {
  visibility: 'ResourceReaders' | 'Administrators'
}

export interface AuditRecordPage<TRecord = AuditRecord> {
  items: TRecord[]
  nextCursor: string | null
  /** How long the installation keeps new records. */
  retentionDays: number
}

/** The people of the installation's records, the latest first. */
export interface PlatformAuditPeople {
  items: { userId: string; email: string | null }[]
  /** Whether there are more people than the read returns. */
  isTruncated: boolean
}

/** A page, or a refusal: the reader's tenant role, or platform role, does not allow this view. */
export type AuditPageResult<TRecord = AuditRecord> =
  { kind: 'page'; page: AuditRecordPage<TRecord> } | { kind: 'denied' }

/** Filters of the tenant and platform histories; the platform history has the same parameters. */
export interface TenantAuditFilter {
  from?: string
  to?: string
  actorType?: AuditActorKind
  actorId?: string
  subjectType?: string
}
