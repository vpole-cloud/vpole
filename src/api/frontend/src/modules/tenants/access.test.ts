// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import {
  accessProblem,
  describeAccess,
  losesGroup,
  maxGroupRoles,
  narrowsAccess,
  sameAccess,
} from './access'
import type { AssignedRoles } from './types'

const groupsOnly = (...ids: string[]): AssignedRoles => ({
  role: null,
  resourceGroupRoles: ids.map((resourceGroupId) => ({ resourceGroupId, role: 'Member' })),
})

describe('accessProblem', () => {
  it('requires a role and one role per chosen group', () => {
    expect(accessProblem(groupsOnly())).toMatch(/at least one group/)
    expect(
      accessProblem({
        ...groupsOnly('a'),
        resourceGroupRoles: [{ resourceGroupId: '', role: 'Viewer' }],
      }),
    ).toMatch(/Choose a group/)
    expect(accessProblem(groupsOnly('a', 'a'))).toMatch(/one role/)
    expect(
      accessProblem(groupsOnly(...Array.from({ length: maxGroupRoles + 1 }, (_, i) => `g${i}`))),
    ).toMatch(/at most/)
    expect(accessProblem(groupsOnly('a'))).toBeNull()
    expect(accessProblem({ role: 'Viewer', resourceGroupRoles: [] })).toBeNull()
  })
})

describe('losesGroup', () => {
  it('reports a group only when every role that reached it ends', () => {
    expect(losesGroup(groupsOnly('a', 'b'), groupsOnly('b'), 'a')).toBe(true)
    expect(losesGroup(groupsOnly('a', 'b'), groupsOnly('b'), 'b')).toBe(false)
    // A tenant-wide role reaches every group, so dropping it loses each group without its own role.
    expect(losesGroup({ role: 'Admin', resourceGroupRoles: [] }, groupsOnly('b'), 'c')).toBe(true)
    expect(losesGroup(groupsOnly('a'), { role: 'Viewer', resourceGroupRoles: [] }, 'a')).toBe(false)
    expect(losesGroup(groupsOnly('a'), groupsOnly('a'), 'c')).toBe(false)
  })

  it('reads grants only after a change that ends access somewhere', () => {
    expect(
      narrowsAccess(
        { role: 'Member', resourceGroupRoles: [] },
        { role: 'Admin', resourceGroupRoles: [] },
      ),
    ).toBe(false)
    expect(narrowsAccess(groupsOnly('a'), groupsOnly('a', 'b'))).toBe(false)
    expect(narrowsAccess(groupsOnly('a', 'b'), groupsOnly('a'))).toBe(true)
    expect(narrowsAccess({ role: 'Viewer', resourceGroupRoles: [] }, groupsOnly('a'))).toBe(true)
  })
})

describe('describeAccess and sameAccess', () => {
  it('names each group and ignores the order of group roles', () => {
    const names = new Map([['a', 'Payments']])
    expect(describeAccess(groupsOnly('a', 'gone'), names)).toBe(
      'Selected groups · Payments: Member · Unlisted group: Member',
    )
    expect(describeAccess({ role: 'Owner', resourceGroupRoles: [] }, names)).toBe(
      'Owner in the tenant',
    )
    expect(sameAccess(groupsOnly('a', 'b'), groupsOnly('b', 'a'))).toBe(true)
    expect(sameAccess(groupsOnly('a'), { ...groupsOnly('a'), role: 'Viewer' })).toBe(false)
  })
})
