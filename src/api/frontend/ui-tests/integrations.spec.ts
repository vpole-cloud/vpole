// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { ada, alpha, beta, memberOf, noResourceGroups } from './support/world'

const connections = '/api/v1/git-provider-connections'
const gitHub = `${connections}/github`
const setupToken = 'a'.repeat(43)
const chooser = '/integrations/connect?github=choose'
// The console opens the tenant that started the setup, not the user's default tenant.
const returned = `${chooser}&tenant=${beta.id}#github-setup=${setupToken}`
const installation = (installationId: string, accountLogin: string, changes: object = {}) => ({
  installationId,
  accountLogin,
  accountType: 'Organization',
  repositorySelection: 'Selected',
  repositoryCount: 4,
  status: 'Available',
  connectedAs: null,
  gitHubUrl: `https://github.com/organizations/${accountLogin}/settings/installations/${installationId}`,
  ...changes,
})
const acme = installation('42', 'Acme')
const example = installation('43', 'example-org')

const world = (api: FakePoleApi, items: object[] = [acme, example]) => {
  memberOf(api, alpha, { ...beta, role: 'Admin' })
  noResourceGroups(api)
  api.json('GET', connections, [])
  api.json('GET', '/api/v1/source-repositories', [])
  api.json('POST', `${gitHub}/installations`, { items, hasMore: false })
}
const refuse = (api: FakePoleApi, status: number, code: string) =>
  api.problem('POST', `${gitHub}/connect`, status, { detail: 'Refused.', code })

const connect = (page: Page) => page.getByRole('button', { name: 'Connect account' })
const connectionName = (page: Page) => page.getByLabel('Connection name')

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('an installed account is chosen and connected once, in the tenant that started', async ({
  page,
  api,
}) => {
  world(api)
  const connection = {
    id: 'connection-1',
    technicalName: 'acme',
    provider: 'GitHub',
    accountLogin: 'Acme',
    accountType: 'Organization',
    repositorySelection: 'Selected',
    createdAtUtc: '2026-11-01T09:00:00Z',
    updatedAtUtc: '2026-11-01T09:00:00Z',
  }
  api.on('POST', `${gitHub}/connect`, () => {
    api.json('GET', connections, [connection])
    api.json('GET', `${connections}/${connection.id}/repositories`, {
      items: [],
      page: 1,
      pageSize: 100,
      hasMore: false,
    })
    return { body: { connectionId: connection.id } }
  })

  await page.goto(returned)
  await expect(page).toHaveURL(chooser)
  await page.reload()
  await page.getByRole('radio', { name: 'Acme' }).check()
  await connect(page).click()

  await expect(page).toHaveURL('/integrations')
  await expect(page.getByText('Acme · Organization')).toBeVisible()
  const [request, ...repeated] = api.requestsTo('POST', `${gitHub}/connect`)
  expect(repeated).toEqual([])
  expect(request.body).toEqual({ setupToken, installationId: '42', technicalName: 'acme' })
  expect(request.headers['x-pole-tenant-id']).toBe(beta.id)

  await page.goBack()
  const ended = page.getByRole('alert')
  await expect(ended).toContainText('This setup can no longer be used')
  // The setup may be spent because it connected the account.
  await expect(ended).not.toContainText('Nothing was connected')
  await ended.getByRole('link', { name: 'Integrations' }).click()
  await expect(page.getByText('Acme · Organization')).toBeVisible()
})

test('the offered name follows the account until the user writes one', async ({ page, api }) => {
  world(api)
  refuse(api, 409, 'git-providers.connections.name-conflict')
  await page.goto(returned)

  await page.getByRole('radio', { name: 'Acme' }).check()
  await expect(connectionName(page)).toHaveValue('acme')
  await page.getByRole('radio', { name: 'example-org' }).check()
  await expect(connectionName(page)).toHaveValue('example-org')
  await connectionName(page).fill('source')
  await page.getByRole('radio', { name: 'Acme' }).check()
  await expect(connectionName(page)).toHaveValue('source')

  await connect(page).click()
  await expect(page.getByRole('alert')).toContainText('already has this name')
  await expect(connectionName(page)).toBeFocused()
})

test('the account that was just installed is chosen, but only from the list', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(`${returned}&installation=43`)
  await expect(page.getByRole('radio', { name: 'example-org' })).toBeChecked()

  await page.goto('/integrations')
  await page.goto(`${returned}&installation=99`)
  await expect(page.getByRole('radio', { name: 'Acme' })).toBeVisible()
  await expect(page.getByRole('radio', { checked: true })).toHaveCount(0)
})

test('a lost answer does not say that the account is not connected', async ({ page, api }) => {
  world(api, [acme])
  api.on('POST', `${gitHub}/connect`, () => ({ status: 504, body: {} }))
  await page.goto(returned)
  await connect(page).click()
  await expect(page.getByRole('alert')).toContainText('did not confirm')

  refuse(api, 404, 'git-providers.github.setup-not-found')
  await connect(page).click()
  await expect(page.getByRole('alert')).toContainText('This setup can no longer be used')
  await expect(page.getByRole('alert').getByRole('link', { name: 'Integrations' })).toBeVisible()
})

test('another account is not chosen instead of a new one that cannot be connected', async ({
  page,
  api,
}) => {
  world(api, [
    acme,
    installation('44', 'empty-org', { status: 'IncompleteAccess', repositoryCount: 0 }),
  ])
  await page.goto(`${returned}&installation=44`)

  await expect(page.getByText('No repositories yet')).toBeVisible()
  await expect(page.getByRole('radio', { name: 'Acme' })).not.toBeChecked()
})

test('an account that changed on GitHub offers a new start', async ({ page, api }) => {
  world(api)
  refuse(api, 409, 'git-providers.github.installation-changed')
  api.json('POST', `${gitHub}/authorize`, {
    authorizeUrl: '/integrations/connect?github=error&reason=oauth-verification-failed',
    expiresAtUtc: '2026-11-01T09:10:00Z',
  })
  await page.goto(returned)
  await page.getByRole('radio', { name: 'Acme' }).check()
  await connect(page).click()

  await expect(page.getByRole('alert')).toContainText('changed on GitHub')
  await page.getByRole('button', { name: 'Start again' }).click()

  await expect(page.getByText('vPole could not read your accounts from GitHub.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Continue to GitHub' })).toBeEnabled()
})

test('an account that cannot be connected says why', async ({ page, api }) => {
  world(api, [
    installation('44', 'empty-org', { status: 'IncompleteAccess', repositoryCount: 0 }),
    installation('45', 'large-org', { status: 'IncompleteAccess', repositoryCount: null }),
    installation('46', 'odd-org', { status: 'Suspended', repositoryCount: null, gitHubUrl: null }),
  ])
  await page.goto(returned)

  const row = (login: string) => page.getByRole('listitem').filter({ hasText: login })
  await expect(row('empty-org')).toContainText('No repositories yet')
  await expect(
    row('empty-org').getByRole('link', { name: 'Choose repositories on GitHub' }),
  ).toHaveAttribute('href', /installations\/44$/)
  await expect(row('large-org')).toContainText('You cannot read every repository')
  await expect(row('odd-org')).toContainText('Suspended on GitHub')
  await expect(row('odd-org').getByRole('link')).toHaveCount(0)
  await expect(connect(page)).toHaveCount(0)
})

test('a setup that belongs to someone else is explained and connects nothing', async ({
  page,
  api,
}) => {
  world(api)
  api.problem('POST', `${gitHub}/installations`, 404, {
    detail: 'The GitHub setup was not found.',
    code: 'git-providers.github.setup-not-found',
  })

  await page.goto(returned)

  await expect(page.getByRole('alert')).toContainText('was started by another user')
  await expect(page.getByRole('button', { name: 'Start again' })).toBeEnabled()
})
