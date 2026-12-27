// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AuditChange } from '../audit/types'

export type ChangeStep = 'Build' | 'Release' | 'Rollout'

export type ChangeActor =
  | { kind: 'User'; userId: string; email: string | null }
  | { kind: 'Credential'; credentialType: string; credentialId: string; name: string }
  | { kind: 'Automation'; sourceType: string; sourceId: string; runId: string | null }

export interface ChangeBuild {
  id: string
  sourceRepositoryId: string
  branch: string
  progress: 'Queued' | 'Running' | 'Built' | 'Failed'
  /** Where a running build is, or where a failed one stopped. */
  phase: string | null
  createdAtUtc: string
  startedAtUtc: string | null
  /** Null also for a finished build that was stored without this time. */
  finishedAtUtc: string | null
}

export type RollbackAvailability =
  | 'Available'
  | 'ServiceNotActive'
  | 'CurrentRelease'
  | 'ManagedByGit'
  | 'ReleaseNotSucceeded'
  | 'BuiltFromSource'
  | 'NoPublicPort'

export interface ChangeRelease {
  id: string
  revision: number
  /** `Succeeded` means that Kubernetes took the release, not that its instances are ready. */
  outcome: 'Pending' | 'Succeeded' | 'Failed' | 'Superseded'
  /** The newest release. The instances may still run an earlier one. */
  isCurrent: boolean
  requestedAtUtc: string
  completedAtUtc: string | null
  image: { server: string; name: string; tag: string; digest: string | null } | null
  /** Null when the release was stored without them. */
  changes: AuditChange[] | null
  rollback: RollbackAvailability
}

/** A build with the release made from it, or a release without a build. */
export interface WebServiceChange {
  /** The ID of the build, or of the release when there was no build. It never changes. */
  id: string
  action: string
  occurredAtUtc: string
  actor: ChangeActor | null
  commit: { sha: string; title: string | null } | null
  stoppedAt: ChangeStep | null
  failure: { code: string; message: string | null } | null
  build: ChangeBuild | null
  release: ChangeRelease | null
}

export interface WebServiceChangePage {
  /** Can be shorter than asked for, or empty, although `nextCursor` says that there is more. */
  items: WebServiceChange[]
  nextCursor: string | null
  /** False when the reader may not read builds here. */
  buildsIncluded: boolean
}

export interface WebServiceChangeDetails {
  change: WebServiceChange
  buildsIncluded: boolean
  externalSource: string | null
  externalBuildUrl: string | null
  variableCount: number | null
  portCount: number | null
  deploymentId: string | null
  deploymentGeneration: number | null
  traceId: string | null
  correlationId: string | null
}
