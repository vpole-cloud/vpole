// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { ada, alpha, beta, memberOf, noResourceGroups } from './support/world'

const connections = '/api/v1/git-provider-connections'
const complete = `${connections}/github/complete`
const confirmationToken = 'a'.repeat(43)
// The console opens the tenant that started the setup, not the user's default tenant.
const returned = `/?view=integrations&github=confirm&tenant=${beta.id}#github-confirmation=${confirmationToken}`
const connection = {
  id: 'connection-1',
  technicalName: 'acme-github',
  provider: 'GitHub',
  accountLogin: 'acme',
  accountType: 'Organization',
  repositorySelection: 'Selected',
  createdAtUtc: '2026-11-01T09:00:00Z',
  updatedAtUtc: '2026-11-01T09:00:00Z',
}

const world = (api: FakePoleApi) => {
  memberOf(api, alpha, { ...beta, role: 'Admin' })
  noResourceGroups(api)
  api.json('GET', connections, [])
  api.json('GET', '/api/v1/source-repositories', [])
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('a GitHub setup is finished once with the session and tenant of the user', async ({
  page,
  api,
}) => {
  world(api)
  api.on('POST', complete, () => {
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

  await expect(page.getByText('GitHub installation connected.')).toBeVisible()
  await expect(page.getByText(connection.technicalName).first()).toBeVisible()
  const [request, ...repeated] = api.requestsTo('POST', complete)
  expect(repeated).toEqual([])
  expect(request.body).toEqual({ confirmationToken })
  expect(request.headers['x-pole-tenant-id']).toBe(beta.id)
  expect(request.headers.authorization).toMatch(/^Bearer /)
  expect(page.url()).not.toContain(confirmationToken)
  expect(new URL(page.url()).searchParams.has('github')).toBe(false)

  await page.reload()
  await expect(page.getByText(connection.technicalName).first()).toBeVisible()
  expect(api.requestsTo('POST', complete)).toHaveLength(1)
})

test('a setup that belongs to someone else is explained and connects nothing', async ({
  page,
  api,
}) => {
  world(api)
  api.problem('POST', complete, 404, {
    detail: 'The GitHub setup was not found.',
    code: 'git-providers.github.setup-not-found',
  })

  await page.goto(returned)

  await expect(page.getByRole('alert')).toContainText('was started by another user')
  await expect(page.getByText('GitHub installation connected.')).toHaveCount(0)
})
