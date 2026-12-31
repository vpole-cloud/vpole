// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { previewFixture } from '../src/modules/gitops/previewFixtures'
import { gitOpsRunFixture, gitOpsSourceFixture } from '../src/modules/gitops/testFixtures'
import type { GitOpsSource } from '../src/modules/gitops/types'
import { expect, test } from './support/fixtures'
import type { Page } from '@playwright/test'
import type { FakePoleApi } from './support/fakePoleApi'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectTextInsideViewport,
  mobile,
  useTheme,
} from './support/layout'
import { gitOpsSource } from './support/gitops'
import { ada, alpha, beta, gitOpsPage, memberOf, noResourceGroups } from './support/world'

const sources = '/api/v1/gitops/sources'

const applied = gitOpsSource('source-applied', {
  status: 'ConfigurationApplied',
  latestRun: { ...gitOpsRunFixture, sourceId: 'source-applied', status: 'ConfigurationApplied' },
  repository: { ...gitOpsSourceFixture.repository, displayUrl: 'https://github.com/acme/platform' },
  synchronization: {
    ...gitOpsSourceFixture.synchronization,
    observedCommit: 'c0ffee1',
    fullyAppliedCommit: 'c0ffee1',
  },
  inventory: { owned: 12, pendingRemoval: 2, revision: 4 },
})

const cache = { kind: 'RedisService', name: 'cache', resourceId: 'redis-cache' }
/** A removal that a connection made by hand and a scope of another source block. */
const blockedReason = {
  resource: cache,
  missingReference: null,
  blockers: [
    {
      resource: { kind: 'ResourceConnection', name: 'api-cache', resourceId: 'connection' },
      required: cache,
      managedBy: 'Manual' as const,
      sourceId: null,
      presence: 'Active' as const,
      page: { resourceTypeId: 'pole/web-service', resourceId: 'service-api' },
    },
    {
      resource: {
        kind: 'IsolationScope',
        name: 'scope-with-a-long-name-'.repeat(4) + 'end',
        resourceId: 'scope',
      },
      required: cache,
      managedBy: 'AnotherSource' as const,
      sourceId: 'source-other',
      presence: 'Active' as const,
      page: null,
    },
  ],
  omittedBlockerCount: 3,
  hiddenBlockerCount: 0,
}
const blockedRun = {
  ...gitOpsRunFixture,
  id: 'run-blocked',
  diagnostics: [
    {
      code: 'GitLifecycleDependencyRetained',
      file: null,
      document: null,
      field: null,
      ...blockedReason,
    },
  ],
}

const listing = (api: FakePoleApi, items: GitOpsSource[], hasMore = false) =>
  api.on('GET', sources, (request) => ({ body: gitOpsPage(request, items, hasMore) }))

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  noResourceGroups(api)
})

test('the list shows the state, the applied commit and the resources of each source', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  listing(api, [applied])

  await page.goto('/gitops')

  const row = page.getByTestId(`resource-row-${applied.id}`)
  await expect(row.getByRole('link', { name: 'acme/platform', exact: true })).toBeVisible()
  await expect(row).toContainText('Synced')
  await expect(row).toContainText('c0ffee1')
  await expect(row).toContainText('12 resources')
  await expect(row).toContainText('2 removed from Git')
  expect(api.requestsTo('GET', sources)[0].query.get('page')).toBe('1')
  await expect(page.getByRole('link', { name: 'New source' })).toBeVisible()
})

test('a viewer sees sources but cannot create one', async ({ page, api }) => {
  memberOf(api, { ...beta, isDefault: true })
  listing(api, [applied])

  await page.goto('/gitops')

  await expect(page.getByTestId(`resource-row-${applied.id}`)).toBeVisible()
  await expect(page.getByRole('link', { name: 'New source' })).toHaveCount(0)
})

test('a failed listing explains the failure without leaking server detail', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  api.problem('GET', sources, 503, { detail: 'mongo: connection refused at 10.0.0.4' })

  await page.goto('/gitops')

  await expect(page.getByText('GitOps sources could not be loaded')).toBeVisible()
  await expect(page.getByText('vPole could not answer this request.')).toBeVisible()
  await expect(page.getByText(/10\.0\.0\.4/)).toHaveCount(0)
})

test('the next page has its own address, which survives a reload and Back', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  listing(api, [applied], true)

  await page.goto('/gitops')
  await page.getByRole('button', { name: 'Next sources' }).click()
  await expect(page).toHaveURL('/gitops?page=2')
  await expect(page.getByText('Page 2')).toBeVisible()

  await page.reload()
  await expect(page.getByText('Page 2')).toBeVisible()
  expect(api.requestsTo('GET', sources).at(-1)!.query.get('page')).toBe('2')
  await page.goBack()
  await expect(page.getByText('Page 1')).toBeVisible()
})

for (const theme of ['light', 'dark'] as const)
  test(`long source names fit a phone and stay readable in the ${theme} theme`, async ({
    page,
    api,
  }) => {
    await page.setViewportSize(mobile)
    await useTheme(page, theme)
    memberOf(api, alpha)
    const long = gitOpsSource('source-long', {
      repository: {
        ...gitOpsSourceFixture.repository,
        displayUrl: `https://github.com/${'a-very-long-organisation-name'.repeat(3)}/${'repository'.repeat(6)}`,
        branch: 'feature/'.repeat(12) + 'branch',
      },
    })
    listing(api, [long, applied])

    await page.goto('/gitops')
    await expect(page.getByTestId(`resource-row-${long.id}`)).toBeVisible()

    await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })

test.describe('a source', () => {
  const sourcePath = `${sources}/${applied.id}`
  const open = (rest = '') => `/gitops/${applied.id}${rest}`

  test('says which commit of the branch vPole has', async ({ page, api }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)

    await page.goto(open())

    const main = page.getByRole('main')
    await expect(main.getByRole('heading', { name: 'acme/platform' })).toBeVisible()
    await expect(page.getByTestId('source-status')).toHaveText('Synced')
    await expect(
      main.getByText('vPole has the configuration of the latest commit that it saw on main.'),
    ).toBeVisible()
    await expect(main.getByRole('button', { name: 'Sync now' })).toBeEnabled()
    // Internal numbers stay behind the technical details.
    await expect(main.getByText('Inventory revision')).toBeHidden()
  })

  test('has no actions for a viewer', async ({ page, api }) => {
    memberOf(api, { ...beta, isDefault: true })
    api.json('GET', sourcePath, applied)

    await page.goto(open())

    await expect(page.getByTestId('source-status')).toHaveText('Synced')
    for (const name of ['Sync now', 'More actions'])
      await expect(page.getByRole('button', { name })).toHaveCount(0)
  })

  test('outside the tenant is not found', async ({ page, api }) => {
    memberOf(api, alpha)
    api.problem('GET', sourcePath, 404, { detail: 'missing', code: 'gitops.source-not-found' })

    await page.goto(open())

    await expect(
      page.getByRole('heading', { name: 'This GitOps source was not found in Alpha' }),
    ).toBeVisible()
  })

  test('syncs after confirmation with the revision the user reviewed', async ({ page, api }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)
    api.json('POST', `${sourcePath}/sync`, { sourceId: applied.id, generation: 2 }, 202)

    await page.goto(open())
    await page.getByRole('button', { name: 'Sync now' }).click()
    const dialog = page.getByRole('dialog', { name: 'Sync main now?' })
    await dialog.getByRole('button', { name: 'Sync now' }).click()

    await expect(page.getByText('vPole reads the branch now.')).toBeVisible()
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
    await page.getByRole('button', { name: 'Sync now' }).click()
    const dialog = page.getByRole('dialog', { name: 'Sync main now?' })
    await dialog.getByRole('button', { name: 'Sync now' }).click()

    await expect(dialog.getByText(/It is not known whether vPole received/)).toBeVisible()
    await dialog.getByRole('button', { name: 'Repeat the same command' }).click()

    await expect(page.getByText('vPole reads the branch now.')).toBeVisible()
    const keys = api
      .requestsTo('POST', `${sourcePath}/sync`)
      .map((request) => (request.body as { idempotencyKey: string }).idempotencyKey)
    expect(keys).toHaveLength(2)
    expect(keys[1]).toBe(keys[0])
  })

  for (const [section, empty, extra] of [
    ['resources', 'No resources yet', { inventoryRevision: 4 }],
    ['runs', 'No runs yet', {}],
    ['plans', 'No plans yet', {}],
  ] as const)
    test(`shows an empty ${section} section`, async ({ page, api }) => {
      memberOf(api, alpha)
      api.json('GET', sourcePath, applied)
      api.on('GET', `${sourcePath}/${section === 'plans' ? 'previews' : section}`, (request) => ({
        body: { ...gitOpsPage(request), ...extra },
      }))

      await page.goto(open(`/${section}`))

      await expect(page.getByRole('main').getByText(empty)).toBeVisible()
    })

  test('a plan is made, approved and followed by its run', async ({ page, api }) => {
    const plan = { ...previewFixture(), inventoryRevision: 4 }
    const run = {
      ...gitOpsRunFixture,
      sourceId: applied.id,
      status: 'Applying' as const,
      lifecycle: { previewId: plan.id, authorization: 'UserConfirmed' as const },
    }
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)
    api.on('GET', `${sourcePath}/previews`, (request) => ({ body: gitOpsPage(request) }))
    api.json('POST', `${sourcePath}/previews`, plan, 201)
    api.json('GET', `${sourcePath}/previews/${plan.id}`, plan)
    api.json('POST', `${sourcePath}/previews/${plan.id}/confirm`, { runId: run.id }, 202)
    api.json('GET', `${sourcePath}/runs/${run.id}`, run)
    api.on('GET', `${sourcePath}/runs/${run.id}/operations`, (request) => ({
      body: gitOpsPage(request),
    }))

    await page.goto(open('/plans'))
    await page.getByRole('link', { name: 'Apply the branch' }).click()
    await page.getByRole('button', { name: 'Show plan' }).click()
    await expect(page).toHaveURL(open(`/plans/${plan.id}`))

    await page.getByRole('button', { name: 'Approve plan…' }).click()
    const dialog = page.getByRole('dialog', { name: 'Apply this plan?' })
    await expect(dialog.getByRole('listitem')).toHaveText(['Secret resource-1'])
    const approve = dialog.getByRole('button', { name: 'Approve and run' })
    await expect(approve).toBeDisabled()
    await dialog.getByRole('checkbox').check()
    await approve.click()

    await expect(page).toHaveURL(open(`/runs/${run.id}`))
    await expect(page.getByRole('link', { name: 'Open its plan' })).toBeVisible()
    // The form is gone, so Back leads to the plan and then to the plans.
    await page.goBack()
    await expect(page).toHaveURL(open(`/plans/${plan.id}`))
    await page.goBack()
    await expect(page).toHaveURL(open('/plans'))
  })

  test('says what blocks a plan and opens the page that manages the blocker', async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, applied)
    api.problem('POST', `${sourcePath}/previews`, 409, {
      detail: 'The requested lifecycle plan is blocked',
      code: 'gitops.preview-blocked',
      reason: 'GitLifecycleDependencyRetained',
      ...blockedReason,
    })

    await page.goto(open('/plans/new?task=apply'))
    await page.getByRole('button', { name: 'Show plan' }).click()

    const message = page.getByRole('alert')
    await expect(message).toContainText('Redis cache cannot be removed or replaced')
    await expect(message.getByRole('listitem').first()).toContainText(
      'Connection api-cache, not managed by Git. Delete it first.',
    )
    await expect(message.getByRole('listitem').last()).toHaveText('and 3 more')
    await expect(message.getByRole('link', { name: 'Open that source' })).toHaveAttribute(
      'href',
      /source-other/,
    )
    await expect(message.getByRole('link', { name: 'api-cache' })).toHaveAttribute(
      'href',
      /service-api/,
    )
  })

  test('shows the stored reason of a blocked run without announcing it', async ({ page, api }) => {
    memberOf(api, alpha)
    api.json('GET', sourcePath, { ...applied, status: 'Blocked', latestRun: blockedRun })

    await page.goto(open())

    await expect(page.getByText(/This was the state when the run ended\./)).toBeVisible()
    await expect(page.getByRole('link', { name: 'api-cache' })).toBeVisible()
    await expect(page.getByRole('alert')).toHaveCount(0)
  })
})

test.describe('every GitOps screen fits desktop and phone and stays readable', () => {
  const long = gitOpsSource('source-long', {
    status: 'ConfigurationApplied',
    repository: {
      ...gitOpsSourceFixture.repository,
      displayUrl: `https://github.com/${'platform-engineering-'.repeat(3)}org/${'deployment-manifests-'.repeat(3)}repo`,
      branch: 'release/'.repeat(6) + 'candidate',
      manifestDirectory: 'clusters/'.repeat(6) + 'production',
    },
    synchronization: {
      ...gitOpsSourceFixture.synchronization,
      observedCommit: 'a'.repeat(40),
      attemptedCommit: 'b'.repeat(40),
      fullyAppliedCommit: 'c'.repeat(40),
    },
  })
  const run = { ...blockedRun, sourceId: long.id }
  const blocked = { ...long, latestRun: run }
  const sourcePath = `${sources}/${long.id}`
  const resource = (rest = '') => `/gitops/${long.id}${rest}`
  const plan = { ...previewFixture(6), id: 'plan-long' }
  // The rest of the plan waits for this one, so the notice about the wait is on the screen too.
  const waits = 'PlanWaitsForErasure'
  Object.assign(plan.actions.items[0], {
    resource: {
      kind: 'RedisService',
      name: 'sessions-'.repeat(6) + 'cache',
      resourceId: 'resource-0',
    },
    warnings: [waits],
    erasure: { afterSeconds: 604_800, atUtc: null },
  })
  plan.summary = { ...plan.summary, warnings: [...plan.summary.warnings, waits] }
  const screens: Record<
    string,
    {
      url: string
      /** Text that shows the screen has its data. */
      ready: string
      check?: (page: Page) => Promise<void>
    }
  > = {
    list: { url: '/gitops', ready: 'acme/platform' },
    overview: {
      url: resource(),
      ready: 'Last seen on',
      // Full commit hashes wrap instead of running off a phone screen.
      check: async (page) => {
        const details = page.locator('details', { hasText: 'Technical details' })
        if ((await details.getAttribute('open')) === null)
          await details.getByText('Technical details').click()
        await expectTextInsideViewport(
          page.getByRole('main').locator('dl dd code').filter({ visible: true }),
        )
      },
    },
    resources: { url: resource('/resources'), ready: 'No resources yet' },
    runs: { url: resource('/runs'), ready: 'ddddddd' },
    run: { url: resource(`/runs/${run.id}`), ready: 'scope-with-a-long-name' },
    plans: { url: resource('/plans'), ready: 'Plan a change' },
    plan: { url: resource(`/plans/${plan.id}`), ready: '7 days after its deletion starts' },
    'form of a plan': { url: resource('/plans/new?task=move'), ready: 'Good to know' },
    settings: { url: resource('/settings'), ready: 'Save changes' },
    'form of a source': { url: '/gitops/new', ready: 'GitHub connection' },
  }

  const world = (api: FakePoleApi) => {
    memberOf(api, alpha)
    listing(api, [long, applied])
    api.json('GET', sourcePath, blocked)
    api.on('GET', `${sourcePath}/resources`, (request) => ({
      body: { ...gitOpsPage(request), inventoryRevision: 0 },
    }))
    api.on('GET', `${sourcePath}/runs`, (request) => ({
      body: gitOpsPage(request, [{ ...run, commit: 'd'.repeat(40) }]),
    }))
    api.json('GET', `${sourcePath}/runs/${run.id}`, run)
    api.on('GET', `${sourcePath}/runs/${run.id}/operations`, (request) => ({
      body: gitOpsPage(request),
    }))
    api.on('GET', `${sourcePath}/previews`, (request) => ({ body: gitOpsPage(request, [plan]) }))
    api.json('GET', `${sourcePath}/previews/${plan.id}`, plan)
    api.json('GET', '/api/v1/git-provider-connections', [
      {
        id: 'connection',
        technicalName: 'acme-github',
        provider: 'GitHub',
        accountLogin: 'acme-platform-engineering-organisation',
        accountType: 'Organization',
        repositorySelection: 'Selected',
        createdAtUtc: '2026-11-01T09:00:00Z',
        updatedAtUtc: '2026-11-01T09:00:00Z',
      },
    ])
    for (const list of ['repositories', 'repositories/repo/branches'])
      api.json('GET', `/api/v1/git-provider-connections/connection/${list}`, {
        items: [],
        page: 1,
        pageSize: 100,
        hasMore: false,
      })
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, screen] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        world(api)

        await page.goto(screen.url)
        await expect(page.getByRole('main').getByText(screen.ready).first()).toBeVisible()

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
          await screen.check?.(page)
        }
      })
})
