// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { accessFor } from '../test/permissionCatalog'
import type { TenantAccess } from '../types'
import { accessAllows, groupPermission, tenantPermission } from './permissions'

const membersManage = tenantPermission('pole/tenants.members.manage')
const redisWrite = groupPermission('pole/redis.write')
const credentialsRead = groupPermission('pole/postgres.credentials.read')
const scoped: TenantAccess = {
  tenantId: 'alpha',
  role: 'Viewer',
  tenant: ['pole/tenants.members.manage'],
  resourceGroups: {
    all: ['pole/redis.write'],
    groups: { production: ['pole/postgres.credentials.read'] },
  },
}

it('grants nothing without an access read', () => {
  expect(accessAllows(null, membersManage)).toBe(false)
  expect(accessAllows(null, redisWrite, { resourceGroupId: 'production' })).toBe(false)
})

it('reads a tenant permission only from the tenant list', () => {
  expect(accessAllows(scoped, membersManage)).toBe(true)
  expect(accessAllows(scoped, tenantPermission('pole/redis.write'))).toBe(false)
  expect(accessAllows(scoped, tenantPermission('pole/tenants.owners.manage'))).toBe(false)
})

it('grants a group permission held in every group to any group and to no group', () => {
  expect(accessAllows(scoped, redisWrite)).toBe(true)
  expect(accessAllows(scoped, redisWrite, { resourceGroupId: 'staging' })).toBe(true)
  expect(accessAllows(scoped, groupPermission('pole/tenants.members.manage'))).toBe(false)
})

it('grants a permission held in one group only for that group', () => {
  expect(accessAllows(scoped, credentialsRead, { resourceGroupId: 'production' })).toBe(true)
  expect(accessAllows(scoped, credentialsRead, { resourceGroupId: 'staging' })).toBe(false)
  expect(accessAllows(scoped, credentialsRead)).toBe(false)
  expect(accessAllows(scoped, credentialsRead, { resourceGroupId: 'constructor' })).toBe(false)
})

it('never reads authorization from the role name', () => {
  const owner = { ...accessFor('alpha', 'Viewer'), role: 'Owner' as const }
  expect(accessAllows(owner, tenantPermission('pole/tenants.owners.manage'))).toBe(false)
  expect(
    accessAllows(accessFor('alpha', 'Owner'), tenantPermission('pole/tenants.owners.manage')),
  ).toBe(true)
})
