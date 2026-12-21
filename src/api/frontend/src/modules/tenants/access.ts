// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AssignedRoles, ResourceGroupRole } from './types'

/** The API's limit of group roles in one assignment. */
export const maxGroupRoles = 100

export interface GroupChoice {
  id: string
  name: string
}

/** Why the roles cannot be saved, or null when they can. */
export function accessProblem({ role, resourceGroupRoles }: AssignedRoles) {
  if (!role && !resourceGroupRoles.length)
    return 'Choose a tenant-wide role or a role in at least one group.'
  if (resourceGroupRoles.some((item) => !item.resourceGroupId)) return 'Choose a group in each row.'
  if (
    new Set(resourceGroupRoles.map((item) => item.resourceGroupId)).size !==
    resourceGroupRoles.length
  )
    return 'Each group can have one role.'
  if (resourceGroupRoles.length > maxGroupRoles)
    return `A member can have roles in at most ${maxGroupRoles} groups.`
  return null
}

export const sameAccess = (left: AssignedRoles, right: AssignedRoles) =>
  left.role === right.role &&
  JSON.stringify(sortGroups(left.resourceGroupRoles)) ===
    JSON.stringify(sortGroups(right.resourceGroupRoles))

const sortGroups = (roles: ResourceGroupRole[]) =>
  [...roles].sort((a, b) => a.resourceGroupId.localeCompare(b.resourceGroupId))

/** Whether the roles reach the group: a tenant-wide role reaches every group. */
const reaches = ({ role, resourceGroupRoles }: AssignedRoles, resourceGroupId: string) =>
  role !== null || resourceGroupRoles.some((item) => item.resourceGroupId === resourceGroupId)

/** Whether a change ends every role of the member in the group, so their grants there outlive their access. */
export const losesGroup = (before: AssignedRoles, after: AssignedRoles, resourceGroupId: string) =>
  reaches(before, resourceGroupId) && !reaches(after, resourceGroupId)

/** Whether a change ends the member's access to any group: dropping the tenant-wide role or a group role. */
export const narrowsAccess = (before: AssignedRoles, after: AssignedRoles) =>
  (before.role !== null && after.role === null) ||
  before.resourceGroupRoles.some((item) => losesGroup(before, after, item.resourceGroupId))

export function describeAccess(roles: AssignedRoles, groups: ReadonlyMap<string, string>) {
  const inGroups = roles.resourceGroupRoles.map(
    (item) => `${groups.get(item.resourceGroupId) ?? 'Unlisted group'}: ${item.role}`,
  )
  return [roles.role ? `${roles.role} in the tenant` : 'Selected groups', ...inGroups].join(' · ')
}
