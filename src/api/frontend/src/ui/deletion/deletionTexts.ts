// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  DeletedPart,
  DeletionBlocker,
  DeletionPlan,
  PlannedDisconnection,
  PlannedResource,
} from '../../data/deletionPlan'

const partNames: Record<DeletedPart, [one: string, many: string]> = {
  Connection: ['connection', 'connections'],
  Address: ['address', 'addresses'],
  Bucket: ['bucket', 'buckets'],
  DeploymentToken: ['deployment token', 'deployment tokens'],
  BackupSchedule: ['backup schedule', 'backup schedules'],
}

export const listed = (items: readonly string[]) =>
  items.length < 2 ? (items[0] ?? '') : `${items.slice(0, -1).join(', ')} and ${items.at(-1)}`

export const partsText = (parts: readonly { kind: DeletedPart; count: number }[]) =>
  listed(parts.map(({ kind, count }) => `${count} ${partNames[kind][count === 1 ? 0 : 1]}`))

/** What one resource that stays loses, and its variables that name it. */
export const disconnectionText = ({ use, loses, variables }: PlannedDisconnection) =>
  `${
    {
      Network: 'Loses access to',
      SecretValues: 'Loses the values of',
      BackupStorage: 'Cannot store new backups without',
      TelemetryExport: 'Cannot send telemetry without',
    }[use]
  } ${loses.name}${variables.length ? `, named in ${listed(variables)}` : ''}`

/** What the losses lead to, once for all resources of the plan. */
export const disconnectionNotes = (items: readonly PlannedDisconnection[]) => {
  const has = (use: PlannedDisconnection['use']) => items.some((item) => item.use === use)
  return [
    ...(has('Network') ? ['Running instances lose the access at once.'] : []),
    ...(has('SecretValues')
      ? [
          'Running instances keep the values that they have. After a restart they do not start again.',
        ]
      : []),
    ...(items.some(({ variables }) => variables.length)
      ? ['The variables stay. Until you change them, every new deployment fails.']
      : []),
    ...(has('BackupStorage') ? ['Backup copies that exist stay.'] : []),
  ]
}

export const blockerText = ({ code, resource }: DeletionBlocker) =>
  ({
    BuildRunning: `A build of ${resource.name} is running. Wait until it ends, then check again.`,
    ManagedByGit: `Git manages ${resource.name}. Remove it from its file, or it would come back.`,
    DeletionNotAllowed: `${resource.name} has to be deleted too, and your access does not allow that. Ask somebody who may delete it.`,
    HiddenDependent: `Something in a group that you cannot see cannot exist without ${resource.name}. Ask somebody who may delete both.`,
  })[code]

export const blockerAction = (code: DeletionBlocker['code'], name: string) =>
  code === 'BuildRunning' ? 'Open the build' : `Open ${name}`

const day = new Intl.DateTimeFormat('en-GB', { dateStyle: 'long' })
const moment = new Intl.DateTimeFormat('en-GB', { dateStyle: 'long', timeStyle: 'short' })
export const dayText = (at: string | number) => day.format(new Date(at))
export const momentText = (at: string | number) => moment.format(new Date(at))

export const sameResource = (one: PlannedResource, other: PlannedResource) =>
  one.resourceType === other.resourceType && one.resourceId === other.resourceId

/** What the main button says: the number, as soon as more than the chosen resource goes. */
export const confirmText = (plan: DeletionPlan, kind: string) =>
  plan.nameRequired
    ? `Delete ${kind} with ${plan.deletions.length} resources`
    : plan.deletions.length === 1
      ? `Delete ${kind}`
      : plan.deletions.length === 2
        ? 'Delete both'
        : `Delete ${plan.deletions.length} resources`
