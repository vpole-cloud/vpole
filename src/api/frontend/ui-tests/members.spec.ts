// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantRole } from '../src/api/types'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { ada, alpha, memberOf, noResourceGroups } from './support/world'

const members = `/api/v1/tenants/${alpha.id}/members`
const invitations = `/api/v1/tenants/${alpha.id}/invitations`
const view = '/?view=members'

const member = (
  id: string,
  email: string,
  role: TenantRole | null,
  resourceGroupRoles: { resourceGroupId: string; role: TenantRole }[] = [],
) => ({
  id,
  tenantId: alpha.id,
  userId: `user-${id}`,
  email,
  role,
  resourceGroupRoles,
  isDefault: true,
  revision: 1,
})
const adaOwner = member('m-ada', 'ada@example.com', 'Owner')
const grace = member('m-grace', 'grace@example.com', 'Member')

const invitation = (id: string, email: string, changes = {}) => ({
  id,
  tenantId: alpha.id,
  email,
  role: 'Viewer' as TenantRole | null,
  resourceGroupRoles: [] as { resourceGroupId: string; role: TenantRole }[],
  revision: 1,
  expiresAtUtc: '2099-01-01T00:00:00Z',
  status: 'Pending',
  deliveryStatus: 'Sent',
  ...changes,
})

const directory = (api: FakePoleApi, rows = [adaOwner, grace], pending: unknown[] = []) => {
  api.json('GET', members, rows)
  api.json('GET', invitations, pending)
}

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  noResourceGroups(api)
})

test('an owner manages roles but cannot demote or remove the last owner', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)

  await page.goto(view)

  const owner = page.getByTestId(`tenant-member-${adaOwner.id}`)
  await expect(owner.getByText('Last owner')).toBeVisible()
  await expect(owner.getByRole('button', { name: 'Remove' })).toBeDisabled()
  await expect(page.getByLabel(`Role for ${grace.email}`)).toBeEnabled()
  await expect(page.getByLabel(`Role for ${grace.email}`).getByRole('option')).toHaveText([
    'Viewer',
    'Member',
    'Admin',
    'Owner',
  ])
})

test('an admin cannot grant or change ownership', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Admin' })
  directory(api)

  await page.goto(view)

  await expect(page.getByTestId(`tenant-member-${adaOwner.id}`)).toContainText('—')
  await expect(page.getByLabel(`Role for ${grace.email}`).getByRole('option')).toHaveText([
    'Viewer',
    'Member',
    'Admin',
  ])
  await expect(page.getByLabel('Role', { exact: true }).getByRole('option')).not.toContainText([
    'Owner',
  ])
})

test('a member sees the roster read-only and no invitations', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Member' })
  api.json('GET', members, [adaOwner, grace])

  await page.goto(view)

  await expect(page.getByTestId(`tenant-member-${grace.id}`)).toBeVisible()
  await expect(page.getByRole('main').getByRole('combobox')).toHaveCount(0)
  await expect(page.getByRole('heading', { name: 'Invite member' })).toHaveCount(0)
  expect(api.requestsTo('GET', invitations)).toEqual([])
})

test('a member of selected groups only is listed without a tenant-wide role', async ({
  page,
  api,
}) => {
  const group = member('m-group', 'group@example.com', null, [
    { resourceGroupId: 'group-a', role: 'Member' },
  ])
  memberOf(api, { ...alpha, role: 'Viewer' })
  api.json('GET', members, [adaOwner, group])

  await page.goto(view)

  await expect(page.getByTestId(`tenant-member-${group.id}`)).toContainText('Selected groups')
})

test('a platform administrator has only the controls of their tenant role', async ({
  page,
  api,
  signIn,
}) => {
  await signIn({ ...ada, roles: ['pole-platform-admin'] })
  memberOf(api, { ...alpha, role: 'Viewer' })
  api.json('GET', members, [adaOwner, grace])

  await page.goto(view)

  await expect(page.getByTestId(`tenant-member-${grace.id}`)).toBeVisible()
  await expect(page.getByRole('main').getByRole('combobox')).toHaveCount(0)
  await expect(page.getByRole('main').getByRole('button', { name: 'Remove' })).toHaveCount(0)
  await expect(page.getByRole('heading', { name: 'Invite member' })).toHaveCount(0)
  expect(api.requestsTo('GET', invitations)).toEqual([])
})

test('an invitation is sent with the trimmed address and listed', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)
  const sent = invitation('inv-1', 'linus@example.com', { role: 'Member' })
  api.json('POST', invitations, sent, 201)

  await page.goto(view)
  await page.getByLabel('Email address').fill('  linus@example.com ')
  await page.getByLabel('Role', { exact: true }).selectOption('Member')
  api.json('GET', invitations, [sent])
  await page.getByRole('button', { name: 'Send invitation' }).click()

  await expect(page.getByTestId('tenant-invitation-inv-1')).toContainText('linus@example.com')
  expect(api.requestsTo('POST', invitations)[0].body).toEqual({
    email: 'linus@example.com',
    role: 'Member',
    resourceGroupRoles: [],
  })
  await expect(page.getByLabel('Email address')).toHaveValue('')
})

test('a role change is refused when the roster changed meanwhile', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)

  await page.goto(view)
  await page.getByLabel(`Role for ${grace.email}`).selectOption('Admin')
  // Someone else made Grace a viewer after the page loaded.
  api.json('GET', members, [adaOwner, { ...grace, role: 'Viewer', revision: 2 }])
  await page
    .getByTestId(`tenant-member-${grace.id}`)
    .getByRole('button', { name: 'Change role' })
    .click()

  await expect(
    page.getByText('This membership changed. Review the current role before continuing.'),
  ).toBeVisible()
  expect(api.requestsTo('PUT', `${members}/${grace.id}`)).toEqual([])
})

test('a role change is saved after re-reading the roster', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)
  api.json('PUT', `${members}/${grace.id}`, { ...grace, role: 'Admin' })

  await page.goto(view)
  await page.getByLabel(`Role for ${grace.email}`).selectOption('Admin')
  await page
    .getByTestId(`tenant-member-${grace.id}`)
    .getByRole('button', { name: 'Change role' })
    .click()

  await expect.poll(() => api.requestsTo('PUT', `${members}/${grace.id}`).length).toBe(1)
  expect(api.requestsTo('PUT', `${members}/${grace.id}`)[0].body).toEqual({
    role: 'Admin',
    resourceGroupRoles: [],
    expectedRevision: 1,
  })
})

test('a tenant-wide role change keeps the roles in single groups', async ({ page, api }) => {
  const roles = [{ resourceGroupId: 'group-a', role: 'Member' as TenantRole }]
  const group = member('m-group', 'group@example.com', null, roles)
  const pending = invitation('inv-group', 'linus@example.com', {
    role: null,
    resourceGroupRoles: roles,
  })
  memberOf(api, alpha)
  directory(api, [adaOwner, group], [pending])
  api.json('PUT', `${members}/${group.id}`, { ...group, role: 'Viewer', revision: 2 })
  api.json('PUT', `${invitations}/${pending.id}`, { ...pending, role: 'Viewer', revision: 2 })

  await page.goto(view)
  const memberRow = page.getByTestId(`tenant-member-${group.id}`)
  await memberRow.getByRole('button', { name: 'Change role' }).click()
  await expect.poll(() => api.requestsTo('PUT', `${members}/${group.id}`).length).toBe(1)
  const invitationRow = page.getByTestId(`tenant-invitation-${pending.id}`)
  await expect(invitationRow).toContainText('Selected groups')
  await invitationRow.getByRole('button', { name: 'Change role' }).click()
  await expect.poll(() => api.requestsTo('PUT', `${invitations}/${pending.id}`).length).toBe(1)

  const body = { role: 'Viewer', resourceGroupRoles: roles, expectedRevision: 1 }
  expect(api.requestsTo('PUT', `${members}/${group.id}`)[0].body).toEqual(body)
  expect(api.requestsTo('PUT', `${invitations}/${pending.id}`)[0].body).toEqual(body)
})

test('removing a member asks for confirmation', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)
  api.on('DELETE', `${members}/${grace.id}`, () => ({ status: 204 }))

  await page.goto(view)
  await page
    .getByTestId(`tenant-member-${grace.id}`)
    .getByRole('button', { name: 'Remove' })
    .click()
  const dialog = page.getByRole('dialog', { name: 'Remove tenant member?' })
  await expect(dialog).toContainText('grace@example.com will lose access to this tenant.')
  // The console re-reads the roster before removing; Grace is gone only once removed.
  const removed = () => api.requestsTo('DELETE', `${members}/${grace.id}`).length > 0
  api.on('GET', members, () => ({ body: removed() ? [adaOwner] : [adaOwner, grace] }))
  await dialog.getByRole('button', { name: 'Remove member' }).click()

  await expect(page.getByTestId(`tenant-member-${grace.id}`)).toHaveCount(0)
  expect(api.requestsTo('DELETE', `${members}/${grace.id}`)).toHaveLength(1)
})

test('expired and undelivered invitations are marked', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(
    api,
    [adaOwner],
    [
      invitation('inv-expired', 'old@example.com', { expiresAtUtc: '2020-01-01T00:00:00Z' }),
      invitation('inv-failed', 'bounce@example.com', { deliveryStatus: 'Failed' }),
    ],
  )

  await page.goto(view)

  await expect(page.getByTestId('tenant-invitation-inv-expired')).toContainText('Expired')
  await expect(page.getByTestId('tenant-invitation-inv-failed')).toContainText('Failed')
})

for (const theme of ['light', 'dark'] as const)
  test(`long addresses fit a phone and stay readable in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await page.setViewportSize(mobile)
    await useTheme(page, theme)
    memberOf(api, alpha)
    const long = `${'very.long.mailbox.name.'.repeat(4)}person@${'department.'.repeat(4)}example.com`
    directory(api, [adaOwner, member('m-long', long, 'Viewer')], [invitation('inv-long', long)])

    await page.goto(view)
    await expect(page.getByTestId('tenant-invitation-inv-long')).toBeVisible()

    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })
