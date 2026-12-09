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

/** A change vPole accepted. It does not say whether the change has been applied. */
export interface AuditRecord {
  id: string
  actionId: string
  occurredAtUtc: string
  actor: AuditActor
  subjects: AuditSubject[]
  changes: AuditChange[]
  visibility: 'ResourceReaders' | 'Administrators'
}

export interface AuditRecordPage {
  items: AuditRecord[]
  nextCursor: string | null
}

/** A page, or a refusal: the reader's tenant role does not allow this view. */
export type AuditPageResult = { kind: 'page'; page: AuditRecordPage } | { kind: 'denied' }

export interface TenantAuditFilter {
  from?: string
  to?: string
  actorType?: AuditActorKind
  actorId?: string
  subjectType?: string
}
