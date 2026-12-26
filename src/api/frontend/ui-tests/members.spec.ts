// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantRole } from '../src/api/types'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { invitation, member } from './support/members'
import { expectReasonInQuestion, refused } from './support/refusals'
import { resourceGroup } from './support/resources'
import { ada, alpha, memberOf, noResourceGroups, page as groupPage } from './support/world'

const members = `/api/v1/tenants/${alpha.id}/members`
const invitations = `/api/v1/tenants/${alpha.id}/invitations`
const view = '/members'

const adaOwner = member('m-ada', 'ada@example.com', 'Owner')
const grace = member('m-grace', 'grace@example.com', 'Member')

const payments = resourceGroup('group-a', { name: 'Payments' })
const reports = resourceGroup('group-b', { name: 'Reports' })
const withGroups = (api: FakePoleApi) =>
  api.on('GET', '/api/v1/resource-groups', (request) => ({
    body: groupPage(request, [payments, reports]),
  }))
const managedGrants = '/api/v1/private-access/grants/manage'
const grant = (id: string, resourceGroupId: string, changes = {}) => ({
  id,
  tenantId: alpha.id,
  subjectUserId: 'user-m-group',
  resourceGroupId,
  resourceType: 'pole/redis',
  resourceId: `redis-${id}`,
  resourceName: `cache-${id}`,
  resourceDeploymentId: `deployment-${id}`,
  endpointId: 'redis',
  createdAtUtc: '2026-11-01T09:00:00Z',
  expiresAtUtc: '2099-01-01T00:00:00Z',
  revoked: false,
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
  await page.getByRole('button', { name: `Edit access of ${grace.email}` }).click()
  const dialog = page.getByRole('dialog', { name: `Access of ${grace.email}` })
  await expect(dialog.getByLabel('Tenant-wide role').getByRole('option')).toHaveText([
    'None: selected groups only',
    'Viewer',
    'Member',
    'Admin',
    'Owner',
  ])
  await dialog.getByRole('button', { name: 'Cancel' }).click()

  // The last owner may change their group roles, never give up ownership.
  await page.getByRole('button', { name: `Edit access of ${adaOwner.email}` }).click()
  const own = page.getByRole('dialog', { name: `Access of ${adaOwner.email}` })
  await own.getByLabel('Tenant-wide role').selectOption('Admin')
  await expect(own.getByText('A tenant must retain at least one owner.')).toBeVisible()
  await expect(own.getByRole('button', { name: 'Save access' })).toBeDisabled()
})

test('an admin cannot grant or change ownership', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Admin' })
  directory(api)

  await page.goto(view)

  await expect(page.getByTestId(`tenant-member-${adaOwner.id}`)).toContainText('—')
  await expect(page.getByLabel('Tenant-wide role').getByRole('option')).not.toContainText(['Owner'])
  await page.getByRole('button', { name: `Edit access of ${grace.email}` }).click()
  await expect(
    page
      .getByRole('dialog', { name: `Access of ${grace.email}` })
      .getByLabel('Tenant-wide role')
      .getByRole('option'),
  ).toHaveText(['None: selected groups only', 'Viewer', 'Member', 'Admin'])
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
  withGroups(api)
  api.json('GET', members, [adaOwner, group])

  await page.goto(view)

  await expect(page.getByTestId(`tenant-member-${group.id}`)).toContainText(
    'Selected groups · Payments: Member',
  )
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
  await page.getByLabel('Tenant-wide role').selectOption('Member')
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
  await page.getByRole('button', { name: `Edit access of ${grace.email}` }).click()
  const dialog = page.getByRole('dialog', { name: `Access of ${grace.email}` })
  await dialog.getByLabel('Tenant-wide role').selectOption('Admin')
  // Someone else made Grace a viewer after the page loaded.
  api.json('GET', members, [adaOwner, { ...grace, role: 'Viewer', revision: 2 }])
  await dialog.getByRole('button', { name: 'Save access' }).click()

  // The modal hides the page, so the refusal is shown in the dialog, which keeps the draft.
  await expect(
    dialog.getByText('This membership changed. Review the current access before saving again.'),
  ).toBeVisible()
  expect(api.requestsTo('PUT', `${members}/${grace.id}`)).toEqual([])
  await expect(dialog.getByLabel('Tenant-wide role')).toHaveValue('Admin')

  // Saving again names the revision just read.
  api.json('PUT', `${members}/${grace.id}`, { ...grace, role: 'Admin', revision: 3 })
  await dialog.getByRole('button', { name: 'Save access' }).click()
  await expect.poll(() => api.requestsTo('PUT', `${members}/${grace.id}`).length).toBe(1)
  expect(api.requestsTo('PUT', `${members}/${grace.id}`)[0].body).toMatchObject({
    role: 'Admin',
    expectedRevision: 2,
  })
})

test('a save refused by the server is shown in the dialog', async ({ page, api }) => {
  memberOf(api, alpha)
  withGroups(api)
  directory(api)
  api.problem('PUT', `${members}/${grace.id}`, 400, {
    detail: 'A role can be granted only in an available resource group.',
  })

  await page.goto(view)
  await page.getByRole('button', { name: `Edit access of ${grace.email}` }).click()
  const dialog = page.getByRole('dialog', { name: `Access of ${grace.email}` })
  await dialog.getByRole('button', { name: 'Add group role' }).click()
  await dialog.getByRole('button', { name: 'Save access' }).click()

  await expect(
    dialog.getByText('A role can be granted only in an available resource group.'),
  ).toBeVisible()
  await expect(
    page.getByText('A role can be granted only in an available resource group.'),
  ).toHaveCount(1)
  await expect(dialog.getByLabel('Group 1', { exact: true })).toHaveValue(payments.id)
})

test('a role change is saved after re-reading the roster', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)
  api.json('PUT', `${members}/${grace.id}`, { ...grace, role: 'Admin' })

  await page.goto(view)
  await page.getByRole('button', { name: `Edit access of ${grace.email}` }).click()
  const dialog = page.getByRole('dialog', { name: `Access of ${grace.email}` })
  await dialog.getByLabel('Tenant-wide role').selectOption('Admin')
  await dialog.getByRole('button', { name: 'Save access' }).click()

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
  await page.getByRole('button', { name: `Edit access of ${group.email}` }).click()
  const memberDialog = page.getByRole('dialog', { name: `Access of ${group.email}` })
  await memberDialog.getByLabel('Tenant-wide role').selectOption('Viewer')
  await memberDialog.getByRole('button', { name: 'Save access' }).click()
  await expect.poll(() => api.requestsTo('PUT', `${members}/${group.id}`).length).toBe(1)
  await expect(page.getByTestId(`tenant-invitation-${pending.id}`)).toContainText('Selected groups')
  await page
    .getByRole('button', { name: `Edit access of the invitation for ${pending.email}` })
    .click()
  const invitationDialog = page.getByRole('dialog', { name: `Access of ${pending.email}` })
  await invitationDialog.getByLabel('Tenant-wide role').selectOption('Viewer')
  await invitationDialog.getByRole('button', { name: 'Save access' }).click()
  await expect.poll(() => api.requestsTo('PUT', `${invitations}/${pending.id}`).length).toBe(1)

  const body = { role: 'Viewer', resourceGroupRoles: roles, expectedRevision: 1 }
  expect(api.requestsTo('PUT', `${members}/${group.id}`)[0].body).toEqual(body)
  expect(api.requestsTo('PUT', `${invitations}/${pending.id}`)[0].body).toEqual(body)
})

test('an invitation can grant roles in selected groups only', async ({ page, api }) => {
  memberOf(api, alpha)
  withGroups(api)
  directory(api)
  api.json(
    'POST',
    invitations,
    invitation('inv-2', 'linus@example.com', {
      role: null,
      resourceGroupRoles: [{ resourceGroupId: reports.id, role: 'Admin' }],
    }),
    201,
  )

  await page.goto(view)
  await page.getByLabel('Email address').fill('linus@example.com')
  await page.getByLabel('Tenant-wide role').selectOption('')
  await expect(
    page.getByText('Choose a tenant-wide role or a role in at least one group.'),
  ).toBeVisible()
  await expect(page.getByRole('button', { name: 'Send invitation' })).toBeDisabled()
  await page.getByRole('button', { name: 'Add group role' }).click()
  await page.getByLabel('Group 1', { exact: true }).selectOption({ label: 'Reports' })
  await page.getByLabel('Role in group 1').selectOption('Admin')
  await page.getByRole('button', { name: 'Send invitation' }).click()

  await expect.poll(() => api.requestsTo('POST', invitations).length).toBe(1)
  expect(api.requestsTo('POST', invitations)[0].body).toEqual({
    email: 'linus@example.com',
    role: null,
    resourceGroupRoles: [{ resourceGroupId: reports.id, role: 'Admin' }],
  })
})

test('ending a group role lists the grants that stay and revokes one on request', async ({
  page,
  api,
}) => {
  const roles = [
    { resourceGroupId: payments.id, role: 'Member' as TenantRole },
    { resourceGroupId: reports.id, role: 'Viewer' as TenantRole },
  ]
  const group = member('m-group', 'group@example.com', null, roles)
  memberOf(api, alpha)
  withGroups(api)
  directory(api, [adaOwner, group])
  api.json('PUT', `${members}/${group.id}`, {
    ...group,
    resourceGroupRoles: [roles[1]],
    revision: 2,
  })
  const kept = grant('kept', payments.id)
  api.onlyFor(
    'GET',
    managedGrants,
    (request) => request.query.get('subjectUserId') === group.userId,
    () => ({
      body: [
        kept,
        // Grants in a group the member keeps, revoked or expired ones are not listed.
        grant('still-reached', reports.id),
        grant('revoked', payments.id, { revoked: true }),
        grant('expired', payments.id, { expiresAtUtc: '2020-01-01T00:00:00Z' }),
      ],
    }),
  )
  api.on('DELETE', `/api/v1/private-access/grants/${kept.id}`, () => ({ status: 204 }))

  await page.goto(view)
  await expect(page.getByTestId(`tenant-member-${group.id}`)).toContainText(
    'Payments: Member · Reports: Viewer',
  )
  await page.getByRole('button', { name: `Edit access of ${group.email}` }).click()
  const dialog = page.getByRole('dialog', { name: `Access of ${group.email}` })
  await dialog.getByRole('button', { name: 'Remove group 1' }).click()
  await dialog.getByRole('button', { name: 'Save access' }).click()

  const panel = page.getByRole('region', { name: 'Private Access grants that stay' })
  // The panel takes focus so a keyboard or screen reader user learns about it.
  await expect(
    panel.getByRole('heading', { name: 'Private Access grants that stay' }),
  ).toBeFocused()
  await expect(panel).toContainText('group@example.com no longer has a role in the groups below.')
  await expect(panel.getByTestId(`stranded-grant-${kept.id}`)).toContainText('cache-kept')
  await expect(panel.getByTestId(`stranded-grant-${kept.id}`)).toContainText('Payments')
  await expect(panel.getByRole('row')).toHaveCount(2)
  expect(api.requestsTo('PUT', `${members}/${group.id}`)[0].body).toEqual({
    role: null,
    resourceGroupRoles: [roles[1]],
    expectedRevision: 1,
  })
  await panel.getByRole('button', { name: 'Revoke the grant to cache-kept' }).click()

  await expect(panel).toHaveCount(0)
  expect(api.requestsTo('DELETE', `/api/v1/private-access/grants/${kept.id}`)).toHaveLength(1)
  expect(
    api.requestsTo('DELETE', `/api/v1/private-access/grants/${kept.id}`)[0].headers,
  ).toMatchObject({
    'x-pole-tenant-id': alpha.id,
  })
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

test('a refused removal of a member is explained in the question', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)
  api.on('DELETE', `${members}/${grace.id}`, refused('Grace still owns a resource group.'))
  await page.goto(view)
  await expectReasonInQuestion(page, {
    open: () =>
      page.getByTestId(`tenant-member-${grace.id}`).getByRole('button', { name: 'Remove' }).click(),
    confirm: 'Remove member',
    reason: 'Grace still owns a resource group.',
  })
})

test('a question does not repeat why an earlier action was refused', async ({ page, api }) => {
  memberOf(api, alpha)
  directory(api)
  const reason = 'This address already has an invitation.'
  api.on('POST', invitations, refused(reason))
  await page.goto(view)
  const row = page.getByTestId(`tenant-member-${grace.id}`)
  for (const name of ['Remove', `Edit access of ${grace.email}`]) {
    await page.getByLabel('Email address').fill('linus@example.com')
    await page.getByRole('button', { name: 'Send invitation' }).click()
    await expect(page.getByText(reason)).toBeVisible()
    await row.getByRole('button', { name }).click()
    await expect(page.getByRole('dialog')).toBeVisible()
    await expect(page.getByText(reason)).toHaveCount(0)
    await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
  }
})
