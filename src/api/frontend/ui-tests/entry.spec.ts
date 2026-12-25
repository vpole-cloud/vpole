// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The pages outside the console: the look, the keyboard and what each one may request. How a session
// starts and ends is in sign-in.spec.ts.
import type { Page } from '@playwright/test'
import { uiTestIdentityProviderUrl } from '../src/test/uiTestKeycloak'
import { expect, test, type FakeIdentityProvider } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { ada, alpha, emptyOverview, memberOf } from './support/world'
import { expectTenant } from './support/shell'

const invited = { ...ada, email: 'ada@example.test' }
const preview = '/api/v1/tenant-invitations/preview'
const invitation = '/invitations#token=invitation-capability'
const invitationTo = (tenantName: string, groups: string[] = []) => ({
  tenantName,
  email: invited.email,
  role: groups.length ? null : 'Viewer',
  resourceGroupRoles: groups.map((resourceGroupName) => ({ resourceGroupName, role: 'Member' })),
  expiresAtUtc: '2027-01-01T00:00:00Z',
})

interface World {
  page: Page
  api: FakePoleApi
  signIn: (identity: typeof ada & { email?: string; emailVerified?: boolean }) => Promise<void>
  identityProvider: FakeIdentityProvider
}
interface EntryCase {
  name: string
  title: string
  sun: 'up' | 'low' | 'none'
  /** The first control that the Tab key reaches. */
  first: string
  open: (world: World) => Promise<void>
}

const pages: EntryCase[] = [
  {
    name: 'opening the console',
    title: 'Opening the console…',
    sun: 'up',
    first: 'Sign in',
    open: async ({ page }) => {
      // An empty answer keeps the browser on the console.
      await page.route(`${uiTestIdentityProviderUrl}/**`, (route) => route.fulfill({ status: 204 }))
      await page.goto('/')
    },
  },
  {
    name: 'signed out',
    title: 'You are signed out',
    sun: 'low',
    first: 'Sign in',
    open: async ({ page }) => void (await page.goto('/signed-out')),
  },
  {
    name: 'session ended',
    title: 'Your session ended',
    sun: 'low',
    first: 'Sign in',
    open: async ({ page, api, signIn }) => {
      memberOf(api, alpha)
      await signIn(ada)
      await page.goto('/unknown')
      await expectTenant(page, alpha.id)
      await page.evaluate(() => window.__POLE_UI_TEST_END_SESSION__!())
    },
  },
  {
    name: 'sign-in unavailable',
    title: 'Sign-in is unavailable',
    sun: 'none',
    first: 'Try again',
    open: async ({ page, identityProvider }) => {
      await identityProvider.setAvailable(false)
      await page.goto('/')
    },
  },
  {
    name: 'no tenant',
    title: 'You have no tenant yet',
    sun: 'low',
    first: 'Check again',
    open: async ({ page, api, signIn }) => {
      memberOf(api)
      await signIn(invited)
      await page.goto('/')
    },
  },
  {
    name: 'an invitation before sign-in',
    title: 'Join Alpha',
    sun: 'up',
    first: 'Sign in',
    open: async ({ page, api }) => {
      api.json('POST', preview, invitationTo('Alpha'))
      await page.goto(invitation)
    },
  },
  {
    name: 'an invitation with long names, ready to accept',
    title: 'Join A-tenant-with-a-very-long-name-that-has-no-spaces-at-all',
    sun: 'up',
    first: 'Accept invitation',
    open: async ({ page, api, signIn }) => {
      api.json(
        'POST',
        preview,
        invitationTo('A-tenant-with-a-very-long-name-that-has-no-spaces-at-all', [
          'applications',
          'a-resource-group-with-a-very-long-name-that-has-no-spaces',
        ]),
      )
      await signIn(invited)
      await page.goto(invitation)
    },
  },
  {
    name: 'an invitation for another email',
    title: 'Join Alpha',
    sun: 'up',
    first: 'Use another account',
    open: async ({ page, api, signIn }) => {
      api.json('POST', preview, invitationTo('Alpha'))
      await signIn({ ...ada, email: 'someone.else@example.test' })
      await page.goto(invitation)
    },
  },
  {
    name: 'an invitation with an unverified email',
    title: 'Join Alpha',
    sun: 'up',
    first: 'Set up account or verify email',
    open: async ({ page, api, signIn }) => {
      api.json('POST', preview, invitationTo('Alpha'))
      await signIn({ ...invited, emailVerified: false })
      await page.goto(invitation)
    },
  },
  {
    name: 'an invitation while sign-in is unavailable',
    title: 'Join Alpha',
    sun: 'none',
    first: 'Try again',
    open: async ({ page, api, identityProvider }) => {
      api.json('POST', preview, invitationTo('Alpha'))
      await identityProvider.setAvailable(false)
      await page.goto(invitation)
    },
  },
  {
    name: 'an expired or used invitation',
    title: 'Invitation unavailable',
    sun: 'low',
    first: 'Open the console',
    open: async ({ page, api }) => {
      api.problem('POST', preview, 410, { detail: 'Invitation unavailable.' })
      await page.goto(invitation)
    },
  },
  {
    name: 'an invitation that did not load',
    title: 'Unable to load the invitation',
    sun: 'low',
    first: 'Try again',
    open: async ({ page, api }) => {
      api.problem('POST', preview, 503, { detail: 'Unavailable.' })
      await page.goto(invitation)
    },
  },
  {
    name: 'an invitation page without an invitation',
    title: 'Join a tenant',
    sun: 'low',
    first: 'Open the console',
    open: async ({ page }) => void (await page.goto('/invitations')),
  },
]

for (const { name, title, sun, first, open } of pages)
  test(`${name}: both themes, a phone, the keyboard and no other site`, async ({
    page,
    api,
    signIn,
    identityProvider,
    baseURL,
  }) => {
    const foreign: string[] = []
    page.on('request', (request) => {
      const { origin, protocol } = new URL(request.url())
      if (
        protocol !== 'data:' &&
        ![new URL(baseURL!).origin, uiTestIdentityProviderUrl].includes(origin)
      )
        foreign.push(request.url())
    })
    await useTheme(page, 'dark')
    await open({ page, api, signIn, identityProvider })

    const main = page.getByRole('main', { name: title })
    await expect(main.getByRole('heading', { level: 1, name: title })).toBeVisible()
    await expect(page).toHaveTitle(`${title} · vPole`)
    // The page follows the chosen theme before the console opens.
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark')
    await expect(page.locator(`svg.field-scene--${sun}[aria-hidden=true]`)).toHaveCount(1)
    await expect(page.locator('.entry')).toHaveCSS('opacity', '1')
    for (const theme of ['dark', 'light']) {
      await page.evaluate((value) => (document.documentElement.dataset.theme = value), theme)
      await expectReadableText(page.locator('.entry'))
      await page.setViewportSize(mobile)
      await expectFitsViewport(page)
      await page.setViewportSize({ width: 1440, height: 900 })
    }

    await page.keyboard.press('Tab')
    const control = main.locator(':focus')
    await expect(control).toHaveText(first)
    await expect(control).toHaveCSS('outline-style', 'solid')
    expect(foreign).toEqual([])
  })

test('checking again finds a new tenant, and a failure keeps the page and its focus', async ({
  page,
  api,
  signIn,
}) => {
  memberOf(api)
  await signIn(invited)
  await page.goto('/unknown')
  await page.getByRole('link', { name: 'Open overview' }).click()
  const main = page.getByRole('main', { name: 'You have no tenant yet' })
  await expect(main).toContainText('Ask an owner to invite ada@example.test.')

  const checkAgain = main.getByRole('button', { name: 'Check again' })
  await checkAgain.press('Enter')
  await expect(main.getByRole('status')).toContainText('Still no tenant.')
  await expect(checkAgain).toBeFocused()

  api.problem('GET', '/api/v1/tenants', 503, { detail: 'Tenant directory is unavailable.' })
  await checkAgain.press('Enter')
  await expect(main.getByRole('alert')).toHaveText('Tenant directory is unavailable.')
  await expect(checkAgain).toBeFocused()

  memberOf(api, alpha)
  emptyOverview(api)
  await checkAgain.press('Enter')
  await expectTenant(page, alpha.id)
})

test('a person without a tenant can sign out', async ({ page, api, signIn, identityProvider }) => {
  memberOf(api)
  await signIn(invited)
  await page.route('**/api/v1/realtime/session', (route) => route.fulfill({ status: 204 }))
  await page.goto('/')
  await page.getByRole('button', { name: 'Sign out' }).click()
  await expect(page.getByRole('heading', { name: 'You are signed out' })).toBeVisible()
  expect(identityProvider.visits.map((visit) => visit.page)).toEqual(['logout'])
})

test('sign-in that recovers returns to the same invitation', async ({
  page,
  api,
  baseURL,
  identityProvider,
}) => {
  api.json('POST', preview, invitationTo('Alpha'))
  await identityProvider.setAvailable(false)
  await page.goto(invitation)
  await expect(page.getByRole('alert')).toContainText('Sign-in is unavailable')

  await identityProvider.setAvailable(true)
  await page.getByRole('button', { name: 'Try again' }).click()
  await page.getByRole('button', { name: 'Sign in' }).click()
  await identityProvider.signIn(invited)

  await expect(page.getByRole('button', { name: 'Accept invitation' })).toBeVisible()
  expect(identityProvider.visits).toEqual([
    { page: 'login', redirectUri: new URL('/invitations', baseURL).href },
  ])
  const tokens = api.requestsTo('POST', preview).map((request) => request.body)
  expect(tokens).toEqual(tokens.map(() => ({ token: 'invitation-capability' })))
})

test('a browser that blocks storage says to open the invitation email again', async ({
  page,
  api,
  identityProvider,
}) => {
  await page.addInitScript(() => {
    Storage.prototype.setItem = () => {
      throw new DOMException('Blocked', 'SecurityError')
    }
  })
  api.json('POST', preview, invitationTo('Alpha'))
  await identityProvider.setAvailable(false)
  await page.goto(invitation)

  await page.getByRole('button', { name: 'Try again' }).click()

  await expect(page.getByText('Open the link in your invitation email again.')).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Join Alpha' })).toBeVisible()
})
