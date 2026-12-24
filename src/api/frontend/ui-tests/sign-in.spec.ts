// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Route } from '@playwright/test'
import { uiTestIdentityProviderUrl } from '../src/test/uiTestKeycloak'
import { expect, test } from './support/fixtures'
import { expectFitsViewport, mobile } from './support/layout'
import { ada, alpha, beta, emptyOverview, memberOf, noResourceGroups } from './support/world'

test('a link opened without a session returns to the same page after sign-in', async ({
  page,
  api,
  baseURL,
  identityProvider,
}) => {
  memberOf(api, alpha, beta)
  emptyOverview(api)
  const link = new URL('/resource-groups#details', baseURL).href

  await page.goto(link)
  await identityProvider.signIn(ada)

  await expect(page.getByLabel('Tenant')).toHaveValue(alpha.id)
  await expect(page.getByRole('button', { name: 'Refresh resource groups' })).toBeVisible()
  await expect(
    page
      .getByRole('navigation', { name: 'Primary' })
      .getByRole('link', { name: 'Resource groups' }),
  ).toHaveAttribute('aria-current', 'page')
  expect(new URL(page.url()).hash).toBe('#details')
  expect(identityProvider.visits).toEqual([{ page: 'login', redirectUri: link }])
})

test('a GitHub setup waits for sign-in, and the identity provider never sees its token', async ({
  page,
  api,
  baseURL,
  identityProvider,
}) => {
  const connections = '/api/v1/git-provider-connections'
  const confirmationToken = 'a'.repeat(43)
  const returned = new URL(`/integrations?github=confirm&tenant=${beta.id}`, baseURL).href
  memberOf(api, alpha, { ...beta, role: 'Admin' })
  noResourceGroups(api)
  api.json('GET', connections, [])
  api.json('GET', '/api/v1/source-repositories', [])
  api.json('POST', `${connections}/github/complete`, { connectionId: 'connection-1' })

  await page.goto(`${returned}#github-confirmation=${confirmationToken}`)
  await identityProvider.signIn(ada)

  await expect(page.getByText('GitHub installation connected.')).toBeVisible()
  await expect(page).toHaveURL('/integrations')
  expect(identityProvider.visits).toEqual([{ page: 'login', redirectUri: returned }])
  const requests = api.requestsTo('POST', `${connections}/github/complete`)
  expect(requests.map((request) => request.body)).toEqual([{ confirmationToken }])
  expect(requests[0].headers['x-pole-tenant-id']).toBe(beta.id)
})

test('a visitor who is still on the console can open sign-in again', async ({
  page,
  api,
  identityProvider,
}) => {
  memberOf(api, alpha)
  emptyOverview(api)
  // An empty answer keeps the browser on the console, as a blocked redirect or its Back button does.
  const provider = `${uiTestIdentityProviderUrl}/**`
  const stay = (route: Route) => route.fulfill({ status: 204 })
  await page.route(provider, stay)
  await page.goto('/')
  const signInButton = page.getByRole('button', { name: 'Sign in' })
  await expect(signInButton).toBeVisible()

  await page.unroute(provider, stay)
  await signInButton.click()
  await identityProvider.signIn(ada)

  await expect(page.getByLabel('Tenant')).toHaveValue(alpha.id)
})

test('nothing is requested from the API before sign-in', async ({
  page,
  api,
  identityProvider,
}) => {
  await page.goto('/gitops')

  await expect(page.getByRole('heading', { name: 'Identity provider' })).toBeVisible()
  expect(identityProvider.visits).toHaveLength(1)
  expect(api.requests).toEqual([])
})

test('signing out shows a page that waits for the user to sign in again', async ({
  page,
  api,
  baseURL,
  signIn,
  identityProvider,
}) => {
  await signIn(ada)
  memberOf(api, alpha)
  emptyOverview(api)
  // Answered outside the fake API: the server has this operation only while realtime is on, and its
  // OpenAPI snapshot is generated with realtime off.
  const closedSessions: string[] = []
  await page.route('**/api/v1/realtime/session', async (route) => {
    closedSessions.push(route.request().method())
    await route.fulfill({ status: 204 })
  })
  await page.goto('/')
  await expect(page.getByText(ada.username, { exact: true })).toBeVisible()

  await page.getByRole('button', { name: 'Log out' }).click()

  await expect(page.getByRole('heading', { name: 'You are signed out' })).toBeVisible()
  expect(identityProvider.visits).toEqual([
    { page: 'logout', redirectUri: new URL('/signed-out', baseURL).href },
  ])
  expect(closedSessions).toEqual(['DELETE'])
  // The provider may still hold a session; only the user's own click starts sign-in.
  await page.getByRole('link', { name: 'Sign in' }).click()
  await expect(page.getByLabel('Tenant')).toHaveValue(alpha.id)
})

test('an unavailable identity provider shows an error, and a retry recovers', async ({
  page,
  api,
  identityProvider,
}) => {
  memberOf(api, alpha)
  emptyOverview(api)
  await page.setViewportSize(mobile)
  await identityProvider.setAvailable(false)

  await page.goto('/')

  await expect(page.getByRole('alert')).toContainText('Sign-in is unavailable')
  await expectFitsViewport(page)
  expect(identityProvider.visits).toEqual([])

  await identityProvider.setAvailable(true)
  await page.getByRole('button', { name: 'Try again' }).click()
  await identityProvider.signIn(ada)
  await expect(page.getByLabel('Tenant')).toHaveValue(alpha.id)
})

test('an invitation is readable before sign-in and is still there after it', async ({
  page,
  api,
  baseURL,
  identityProvider,
}) => {
  api.json('POST', '/api/v1/tenant-invitations/preview', {
    tenantName: 'Alpha',
    email: 'ada@example.test',
    role: 'Viewer',
    resourceGroupRoles: [],
    expiresAtUtc: '2027-01-01T00:00:00Z',
  })

  await page.goto('/invitations#token=invitation-capability')
  await expect(page.getByText('You are invited to')).toBeVisible()
  expect(identityProvider.visits).toEqual([])
  await page.getByRole('button', { name: 'Sign in' }).click()
  await identityProvider.signIn(ada)

  await expect(page.getByRole('button', { name: 'Accept invitation' })).toBeVisible()
  expect(identityProvider.visits).toEqual([
    { page: 'login', redirectUri: new URL('/invitations', baseURL).href },
  ])
})
