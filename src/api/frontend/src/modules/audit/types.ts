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

export interface AuditSubject {
  type: string
  id: string
  name: string
  resourceGroupId: string | null
}

export interface AuditChange {
  field: string
  values: { before: string | null; after: string | null } | null
}

/** A platform operation vPole accepted. It does not say whether the change has been applied. */
export interface PlatformAuditRecord {
  id: string
  actionId: string
  occurredAtUtc: string
  actor: AuditActor
  subjects: AuditSubject[]
  changes: AuditChange[]
}

/** A tenant change vPole accepted. It does not say whether the change has been applied. */
export interface AuditRecord extends PlatformAuditRecord {
  visibility: 'ResourceReaders' | 'Administrators'
}

export interface AuditRecordPage<TRecord = AuditRecord> {
  items: TRecord[]
  nextCursor: string | null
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
