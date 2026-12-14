// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import { expectFitsViewport, expectReadableText, mobile } from './support/layout'
import { ada, alpha, memberOf, noResourceGroups } from './support/world'

const tenantId = '6750a1b2c3d4e5f60718293a'
const recovery = `/api/v1/platform/tenants/${tenantId}/owner-recovery`
const view = '/?view=owner-recovery'
const administrator = { ...ada, roles: ['pole-platform-admin'] }

const fill = async (page: import('@playwright/test').Page, email = 'owner@example.com') => {
  await page.getByLabel('Tenant ID').fill(` ${tenantId} `)
  await page.getByLabel('Email address').fill(email)
  await page.getByLabel('Reason').fill('  Ticket 4711: the only owner left  ')
}

test.beforeEach(async ({ api }) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  noResourceGroups(api)
})

test('a platform administrator promotes a member without a tenant header', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  api.json('POST', recovery, {
    tenantId,
    email: 'owner@example.com',
    result: 'Promoted',
    memberId: 'member-1',
    invitationId: null,
    invitationExpiresAtUtc: null,
  })

  await page.goto(view)
  await fill(page)
  await page.getByRole('button', { name: 'Recover owner' }).click()

  await expect(page.getByRole('status')).toContainText(
    `owner@example.com is now an Owner of tenant ${tenantId}.`,
  )
  const [request] = api.requestsTo('POST', recovery)
  expect(request.body).toEqual({
    email: 'owner@example.com',
    reason: 'Ticket 4711: the only owner left',
  })
  expect(request.headers['x-pole-tenant-id']).toBeUndefined()
  await expect(page.getByLabel('Tenant ID')).toHaveValue('')
})

test('a non-member is invited as Owner', async ({ page, api, signIn }) => {
  await signIn(administrator)
  api.json('POST', recovery, {
    tenantId,
    email: 'new.owner@example.com',
    result: 'Invited',
    memberId: null,
    invitationId: 'invitation-1',
    invitationExpiresAtUtc: '2099-01-01T00:00:00Z',
  })

  await page.goto(view)
  await fill(page, 'new.owner@example.com')
  await page.getByRole('button', { name: 'Recover owner' }).click()

  await expect(page.getByRole('status')).toContainText(
    `An Owner invitation for tenant ${tenantId} was sent to new.owner@example.com`,
  )
  await expect(page.getByRole('status')).toContainText(
    'The recipient becomes an Owner after accepting it.',
  )
})

test('a pending invitation and an unknown tenant are explained and keep the draft', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  // The latest registration answers first. The declared problem details carry no extension members.
  api.problem('POST', recovery, 404, { detail: 'Tenant not found' }, 1)
  api.problem('POST', recovery, 409, { detail: 'An active invitation already exists.' }, 1)

  await page.goto(view)
  await fill(page)
  await page.getByRole('button', { name: 'Recover owner' }).click()
  await expect(page.getByRole('alert')).toContainText(
    'An invitation for this email address is still pending in this tenant.',
  )
  await page.getByRole('button', { name: 'Recover owner' }).click()

  await expect(page.getByRole('alert')).toContainText('Tenant not found. Check the tenant ID.')
  await expect(page.getByLabel('Email address')).toHaveValue('owner@example.com')
})

test('users without the platform role do not see owner recovery', async ({ page, signIn }) => {
  await signIn(ada)

  await page.goto(view)

  await expect(
    page
      .getByRole('navigation', { name: 'Primary' })
      .getByRole('button', { name: 'Owner recovery' }),
  ).toHaveCount(0)
  await expect(page.getByRole('main')).toContainText(
    'Owner recovery is available to platform administrators.',
  )
})

test('the form fits a phone and stays readable', async ({ page, signIn }) => {
  await signIn(administrator)
  await page.setViewportSize(mobile)

  await page.goto(view)
  await expect(page.getByRole('button', { name: 'Recover owner' })).toBeVisible()

  await expectFitsViewport(page)
  await expectReadableText(page.getByRole('main'))
})
