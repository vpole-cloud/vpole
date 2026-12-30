// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** A resource as a deletion plan names it. The caller may read every resource that has a name here. */
export interface PlannedResource {
  resourceType: string
  resourceId: string
  name: string
  /** The name of its resource group; null for a resource that belongs to no group. */
  group: string | null
}

export interface PlannedDeletion {
  resource: PlannedResource
  /** The other resource of the plan that it cannot exist without; null for what the user chose. */
  needs: PlannedResource | null
  /** What belongs to it and goes with it, such as its addresses. */
  parts: { kind: DeletedPart; count: number }[]
  data: 'None' | 'Kept' | 'Erased'
  /** The newest finished backup, `None` without one, and null for a kind that vPole does not back up. */
  lastBackup:
    { completedAtUtc: string; storage: { resourceId: string; name: string } } | 'None' | null
}
export type DeletedPart = 'Connection' | 'Address' | 'Bucket' | 'DeploymentToken' | 'BackupSchedule'

/** Something that uses a deleted resource and stays. */
export interface PlannedDisconnection {
  resource: PlannedResource
  loses: PlannedResource
  use: 'Network' | 'SecretValues' | 'BackupStorage' | 'TelemetryExport'
  /** The variables that still name what is gone. */
  variables: string[]
}

/** What the user has to solve before the deletion. */
export interface DeletionBlocker {
  code: 'BuildRunning' | 'ManagedByGit' | 'DeletionNotAllowed'
  resource: PlannedResource
  /** Where to solve it. */
  at: { resourceType: string; resourceId: string; name: string; section?: string; item?: string }
}

/** Everything that a deletion does, before the user confirms it. */
export interface DeletionPlan {
  /** Send it back with the deletion. It covers the whole plan, also what is only counted; null while blocked. */
  confirmation: string | null
  resource: PlannedResource
  deletions: PlannedDeletion[]
  disconnections: { visible: PlannedDisconnection[]; hiddenCount: number }
  keptForDays: number
  blockers: DeletionBlocker[]
  /** Whether the user types the name of the resource, as for a group with data. */
  nameRequired: boolean
}

/** One step of a deletion that was accepted. */
export interface DeletionStep {
  id: string
  label: string
  state: 'Waiting' | 'Running' | 'Done' | 'Failed'
  /** Why it failed, and what vPole does about it. */
  failure?: string
}
