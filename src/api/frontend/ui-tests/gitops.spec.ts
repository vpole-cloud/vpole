// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { gitOpsSourceFixture } from '../src/modules/gitops/testFixtures'
import type { GitOpsSource } from '../src/modules/gitops/types'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { ada, alpha, beta, gitOpsPage, memberOf, noResourceGroups } from './support/world'

const sources = '/api/v1/gitops/sources'

const source = (id: string, changes: Partial<GitOpsSource> = {}): GitOpsSource => ({
  ...gitOpsSourceFixture,
  id,
  latestRun: { ...gitOpsSourceFixture.latestRun!, sourceId: id },
  ...changes,
})

const applied = source('source-applied', {
  status: 'ConfigurationApplied',
  repository: { ...gitOpsSourceFixture.repository, displayUrl: 'https://github.com/acme/platform' },
  synchronization: { ...gitOpsSourceFixture.synchronization, fullyAppliedCommit: 'c0ffee1' },
  inventory: { owned: 12, pendingRemoval: 2, revision: 4 },
})

const listing = (api: FakePoleApi, items: GitOpsSource[], hasMore = false) =>
  api.on('GET', sources, (request) => ({ body: gitOpsPage(request, items, hasMore) }))

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  noResourceGroups(api)
})

test('the catalog lists each source with its execution, applied commit and inventory', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  listing(api, [applied])

  await page.goto('/?view=gitops')

  const row = page.getByTestId(`resource-row-${applied.id}`)
  await expect(row.getByRole('link', { name: /acme\/platform/ })).toBeVisible()
  await expect(row).toContainText('ConfigurationApplied')
  await expect(row).toContainText('c0ffee1')
  await expect(row).toContainText('12 / 2')
  expect(api.requestsTo('GET', sources)[0].query.get('page')).toBe('1')
  await expect(page.getByRole('button', { name: 'New source' })).toBeVisible()
})

test('a viewer sees sources but cannot create one', async ({ page, api }) => {
  memberOf(api, { ...beta, isDefault: true })
  listing(api, [applied])

  await page.goto('/?view=gitops')

  await expect(page.getByTestId(`resource-row-${applied.id}`)).toBeVisible()
  await expect(page.getByRole('button', { name: 'New source' })).toHaveCount(0)
})

test('sources show a loading state until the server answers', async ({ page, api }) => {
  memberOf(api, alpha)
  api.on('GET', sources, (request) => ({ body: gitOpsPage(request, [applied]), delayMs: 1500 }))

  await page.goto('/?view=gitops')

  await expect(page.getByText('Loading sources…')).toBeVisible()
  await expect(page.getByTestId(`resource-row-${applied.id}`)).toBeVisible()
  await expect(page.getByText('Loading sources…')).toHaveCount(0)
})

test('a tenant without sources is told so', async ({ page, api }) => {
  memberOf(api, alpha)
  listing(api, [])

  await page.goto('/?view=gitops')

  await expect(page.getByText('No GitOps sources yet.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Next sources' })).toBeDisabled()
})

test('a failed listing explains the failure without leaking server detail', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  api.problem('GET', sources, 503, { detail: 'mongo: connection refused at 10.0.0.4' })

  await page.goto('/?view=gitops')

  await expect(page.getByText('Sources unavailable.')).toBeVisible()
  await expect(
    page.getByText('GitOps request failed. Refresh the current server state.'),
  ).toBeVisible()
  await expect(page.getByText(/10\.0\.0\.4/)).toHaveCount(0)
})

test('refreshing after a failure keeps the rows already loaded', async ({ page, api }) => {
  memberOf(api, alpha)
  listing(api, [applied])

  await page.goto('/?view=gitops')
  await expect(page.getByTestId(`resource-row-${applied.id}`)).toBeVisible()
  api.problem('GET', sources, 503, { detail: 'unavailable' })
  await page.getByRole('button', { name: 'Refresh sources' }).click()

  await expect(page.getByText(/Previously loaded rows remain visible/)).toBeVisible()
  await expect(page.getByTestId(`resource-row-${applied.id}`)).toBeVisible()
})

test('the next page requests the following sources', async ({ page, api }) => {
  memberOf(api, alpha)
  listing(api, [applied], true)

  await page.goto('/?view=gitops')
  await page.getByRole('button', { name: 'Next sources' }).click()

  await expect(page.getByText('Page 2')).toBeVisible()
  await expect
    .poll(() => api.requestsTo('GET', sources).map((request) => request.query.get('page')))
    .toContain('2')
})

for (const theme of ['light', 'dark'] as const)
  test(`long source names fit a phone and stay readable in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await page.setViewportSize(mobile)
    await useTheme(page, theme)
    memberOf(api, alpha)
    const long = source('source-long', {
      repository: {
        ...gitOpsSourceFixture.repository,
        displayUrl: `https://github.com/${'a-very-long-organisation-name'.repeat(3)}/${'repository'.repeat(6)}`,
        branch: 'feature/'.repeat(12) + 'branch',
      },
      synchronization: {
        ...gitOpsSourceFixture.synchronization,
        fullyAppliedCommit: 'f'.repeat(40),
      },
    })
    listing(api, [long, applied])

    await page.goto('/?view=gitops')
    await expect(page.getByTestId(`resource-row-${long.id}`)).toBeVisible()

    await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })

test.describe('a source', () => {
  const sourcePath = `${sources}/${applied.id}`
  const open = (section = 'overview') =>
    `/?view=gitops&resource=${applied.id}&tenant=${alpha.id}&section=${section}`

  test('shows its repository, execution and commands for a manager', async ({ page, api }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)

    await page.goto(open())

    const main = page.getByRole('main')
    await expect(main.getByText('Repository: https://github.com/acme/platform')).toBeVisible()
    await expect(main.getByText('Activity: Active · Execution: ConfigurationApplied')).toBeVisible()
    await expect(main.getByText('12 owned · 2 pending removal · revision 4')).toBeVisible()
    for (const command of ['Sync', 'Pause'])
      await expect(main.getByRole('button', { name: command, exact: true })).toBeEnabled()
  })

  test('cannot be commanded by a viewer', async ({ page, api }) => {
    memberOf(api, { ...beta, isDefault: true })
    api.json('GET', sourcePath, applied)

    await page.goto(`/?view=gitops&resource=${applied.id}&tenant=${beta.id}&section=overview`)

    await expect(page.getByRole('button', { name: 'Sync', exact: true })).toBeDisabled()
    await expect(page.getByRole('button', { name: 'Pause', exact: true })).toBeDisabled()
  })

  test('outside the tenant is reported as unavailable', async ({ page, api }) => {
    memberOf(api, alpha)
    api.problem('GET', sourcePath, 404, { detail: 'missing', code: 'gitops.source-not-found' })

    await page.goto(open())

    await expect(page.getByText('Source unavailable in this tenant.')).toBeVisible()
    await expect(
      page.getByText('This source or run is unavailable in the current tenant.'),
    ).toBeVisible()
  })

  test('syncs after confirmation with the revision the user reviewed', async ({ page, api }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)
    api.json('POST', `${sourcePath}/sync`, { sourceId: applied.id, generation: 2 }, 202)

    await page.goto(open())
    await page.getByRole('button', { name: 'Sync', exact: true }).click()
    const dialog = page.getByRole('dialog', { name: 'Sync current branch?' })
    await dialog.getByRole('button', { name: 'Confirm sync' }).click()

    await expect(page.getByText(/sync accepted/)).toBeVisible()
    const [sync] = api.requestsTo('POST', `${sourcePath}/sync`)
    expect(sync.body).toEqual({
      expectedRevision: applied.revision,
      idempotencyKey: expect.any(String),
    })
    expect(sync.headers['x-pole-tenant-id']).toBe(alpha.id)
  })

  test('repeats an unanswered sync with the same idempotency key', async ({ page, api }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)
    api.json('POST', `${sourcePath}/sync`, { sourceId: applied.id, generation: 2 }, 202)
    api.problem('POST', `${sourcePath}/sync`, 503, { detail: 'gateway timeout' }, 1)

    await page.goto(open())
    await page.getByRole('button', { name: 'Sync', exact: true }).click()
    const dialog = page.getByRole('dialog', { name: 'Sync current branch?' })
    await dialog.getByRole('button', { name: 'Confirm sync' }).click()

    await expect(dialog.getByText(/The server outcome is unknown/)).toBeVisible()
    await dialog.getByRole('button', { name: 'Repeat same command' }).click()

    await expect(page.getByText(/sync accepted/)).toBeVisible()
    const keys = api
      .requestsTo('POST', `${sourcePath}/sync`)
      .map((request) => (request.body as { idempotencyKey: string }).idempotencyKey)
    expect(keys).toHaveLength(2)
    expect(keys[1]).toBe(keys[0])
  })

  test('explains a sync rejected because the source changed', async ({ page, api }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)
    api.problem('POST', `${sourcePath}/sync`, 409, {
      detail: 'Revision 1 is stale.',
      code: 'gitops.revision-conflict',
    })

    await page.goto(open())
    await page.getByRole('button', { name: 'Sync', exact: true }).click()
    await page.getByRole('button', { name: 'Confirm sync' }).click()

    await expect(
      page.getByText('Source configuration changed. Refresh and review your changes.'),
    ).toBeVisible()
    await expect(page.getByRole('button', { name: 'Repeat same command' })).toHaveCount(0)
  })

  for (const [section, empty, extra] of [
    ['resources', 'This source owns no resources.', { inventoryRevision: 4 }],
    ['runs', 'No runs yet.', {}],
    ['previews', 'No lifecycle previews yet.', {}],
  ] as const)
    test(`shows an empty ${section} section`, async ({ page, api }) => {
      memberOf(api, alpha)
      api.json('GET', sourcePath, applied)
      api.on('GET', `${sourcePath}/${section}`, (request) => ({
        body: { ...gitOpsPage(request), ...extra },
      }))

      await page.goto(open(section))

      await expect(page.getByRole('main').getByText(empty)).toBeVisible()
    })

  test('reports preview history it could not load instead of loading forever', async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)
    api.problem('GET', `${sourcePath}/previews`, 503, { detail: 'unavailable' })

    await page.goto(open('previews'))

    await expect(page.getByText('Preview history unavailable.')).toBeVisible()
    await expect(page.getByText('Loading preview history…')).toHaveCount(0)
  })
})
