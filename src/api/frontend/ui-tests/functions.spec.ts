// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import {
  functionApp,
  functionPages,
  functionRelease,
  httpHandler,
  shopHandlers,
  shopUsage,
  timerHandler,
  type Release,
} from './support/functions'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { operation, placement, resourceGroup } from './support/resources'
import { ada, alpha, groupMemberOf, memberOf, page as emptyPage } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const id = 'fn-shop-jobs'
const live = functionRelease(id, 4, Object.values(shopHandlers))
const broken = (number: number, message = 'The container answered nothing.') =>
  functionRelease(id, number, [httpHandler('create-order')], {
    type: 'failed',
    failure: { code: 'readiness', message },
  })
const shopJobs = (
  api: FakePoleApi,
  releases: Release[] = [live],
  more: Partial<Parameters<typeof functionPages>[2]> = {},
) =>
  functionPages(api, group, {
    app: functionApp(id, group, releases, { name: 'shop-jobs' }),
    releases,
    ...more,
  })
const problem = (status: number, detail: string) => ({
  status,
  headers: { 'Content-Type': 'application/problem+json' },
  body: { status, title: 'Problem', detail },
})

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

for (const theme of ['light', 'dark'] as const)
  test(`the list and the overview are readable and as wide as the screen, ${theme}`, async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    const longest = 'a-handler-with-the-longest-name-that-a-function-may-have-in-vpole'
    const release = functionRelease(id, 4, [
      ...Object.values(shopHandlers),
      httpHandler(longest, { route: `${longest}/{identifier}/${longest}`, exposure: 'Internal' }),
    ])
    const { address } = shopJobs(api, [broken(5, 'x'.repeat(600)), release], {
      usage: shopUsage(release),
    })
    await useTheme(page, theme)
    for (const url of ['/functions', address]) {
      await page.goto(url)
      const main = page.getByRole('main')
      await expect(main.getByText('shop-jobs').first()).toBeVisible()
      if (url === address) await expect(main.getByRole('img')).toBeVisible()
      for (const size of [mobile, desktop]) {
        await page.setViewportSize(size)
        await expectFitsViewport(page)
        await expectReadableText(main)
      }
    }
  })

test('the list says which release the handlers belong to, and opens a function by keyboard', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { state } = shopJobs(api, [broken(1)])
  await page.goto('/functions')
  const row = page.getByTestId(`resource-row-${id}`)
  await expect(row).toContainText('Failed')
  await expect(row).toContainText('1 HTTP')
  await expect(row).toContainText('In release 1, which is not live')
  state.app = functionApp(id, group, [live], { name: 'shop-jobs' })
  state.releases = [live]
  await page.reload()
  await expect(row).toContainText('Ready')
  await expect(row).toContainText('2 HTTP, 2 timers')
  await expect(row).not.toContainText('not live')
  await row.getByRole('link', { name: 'shop-jobs' }).focus()
  await page.keyboard.press('Enter')
  await expect(page.getByRole('heading', { name: 'shop-jobs' })).toBeVisible()
  await page.goBack()
  await expect(page).toHaveURL('/functions')
})

test('the search stays in the address after Reload and Back', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api)
  await page.goto('/functions')
  await page.getByPlaceholder('Find by name').fill('shop')
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()
  await expect(page).toHaveURL(/search=shop/)
  await page.reload()
  await expect(page.getByPlaceholder('Find by name')).toHaveValue('shop')
  await page.goBack()
  await expect(page.getByPlaceholder('Find by name')).toHaveValue('')
})

test('handlers show the address of a public route as text, and the zone of a schedule', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [live], { usage: shopUsage(live) })
  await page.goto(address)
  const handlers = page.getByRole('region', { name: 'Handlers' })
  await expect(handlers).toContainText('https://functions.example.com/functions/shop-jobs/orders')
  // Opening the address would call the function.
  await expect(handlers.getByRole('link')).toHaveCount(0)
  await expect(handlers.getByRole('button', { name: /^Copy address of/ })).toHaveCount(2)
  await expect(handlers).toContainText('Every day at 03:00 UTC. Next:')
  await expect(handlers).toContainText('your time')
  await expect(handlers.getByRole('listitem').filter({ hasText: 'nightly-report' })).toContainText(
    '1 run3 failed attempts',
  )
})

test.describe('in a zone whose day differs from the UTC day', () => {
  test.use({ timezoneId: 'Europe/Kyiv' })
  test('the next time of a timer is in the zone of the reader, and moves on when it passes', async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    const release = functionRelease(id, 1, [timerHandler('weekly', '30 23 * * 0')])
    const { address } = shopJobs(api, [release])
    // A Sunday in UTC, and already Monday in Kyiv.
    await page.clock.setFixedTime('2026-12-27T23:00:00Z')
    await page.goto(address)
    const handler = page.getByRole('region', { name: 'Handlers' }).getByRole('listitem')
    await expect(handler).toContainText('Every Sunday at 23:30 UTC. Next: Mon, Dec 28, 01:30')
    await expect(handler).toContainText('your time')
    await page.clock.setFixedTime('2026-12-27T23:30:01Z')
    // The page reads the clock every ten seconds.
    await expect(handler).toContainText('Next: Mon, Jan 4, 01:30', { timeout: 15_000 })
  })
})

test('an empty list says how a function is made', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api)
  api.on('GET', '/api/v1/function-apps', (request) => ({ body: emptyPage(request) }))
  await page.goto('/functions')
  await expect(page.getByRole('main')).toContainText('No functions yet')
  await expect(page.getByRole('main')).toContainText(
    'Functions are created through the API or from a Git repository.',
  )
})

test('without an address of the installation the page shows the path and says why', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [live], { address: null })
  await page.goto(address)
  const handlers = page.getByRole('region', { name: 'Handlers' })
  await expect(handlers).toContainText('/functions/shop-jobs/orders')
  await expect(handlers).toContainText('A platform administrator can set it.')
  await expect(handlers.getByRole('button', { name: /^Copy address/ })).toHaveCount(0)
})

test('an internal handler has no public address, and the page says who can reach it', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const release = functionRelease(id, 1, [httpHandler('reset', { exposure: 'Internal' })])
  const { address } = shopJobs(api, [release])
  await page.goto(address)
  const handlers = page.getByRole('region', { name: 'Handlers' })
  await expect(handlers).toContainText('/functions/shop-jobs/reset')
  await expect(handlers).not.toContainText('https://')
  await expect(handlers).toContainText('vPole does not check who calls.')
})

test('a failed update is explained although the function is ready', async ({ page, api }) => {
  memberOf(api, alpha)
  const message = '<b>exit 1</b> https://evil.example.com'
  const { address } = shopJobs(api, [broken(5, message), live])
  await page.goto(address)
  const main = page.getByRole('main')
  await expect(main).toContainText('Release 5 did not start. Release 4 stays live.')
  await expect(main).toContainText('The container did not become ready.')
  // The container of a tenant can write the message, so it stays text.
  await expect(main.getByText(message)).toBeVisible()
  await expect(main.locator('a[href*="evil"]')).toHaveCount(0)
  await expect(main.getByRole('region', { name: 'Handlers' })).toContainText('sync-stock')
})

test('a function whose only release failed does not look as if its handlers work', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [broken(1)])
  await page.goto(address)
  const main = page.getByRole('main')
  await expect(main).toContainText('Release 1 did not start. No release is live.')
  const handlers = main.getByRole('region', { name: 'Handlers' })
  await expect(handlers).toContainText('It is not live, so nothing starts them now.')
  await expect(handlers).not.toContainText('https://')
  await expect(main.getByRole('region', { name: 'Live release' })).toContainText(
    'No release is live',
  )
})

test('a function without a release says so', async ({ page, api }) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [])
  await page.goto(address)
  await expect(page.getByRole('region', { name: 'Handlers' })).toContainText(
    'This function has no release yet.',
  )
  await expect(page.getByRole('main')).toContainText('Not configured yet')
})

test('the chart has the same numbers as a table', async ({ page, api }) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [live], { usage: shopUsage(live) })
  await page.goto(address)
  const attempts = page.getByRole('region', { name: 'Attempts by hour' }).first()
  await expect(attempts.getByRole('img')).toHaveAccessibleName(
    /failed attempts in the last 24 hours/,
  )
  await attempts.getByRole('img').hover()
  await expect(attempts).toContainText(/[1-9]\d* succeeded/)
  await attempts.getByRole('button', { name: 'Show as a table' }).focus()
  await page.keyboard.press('Enter')
  await expect(attempts.getByRole('row')).toHaveCount(25)
  await attempts.getByRole('button', { name: 'Show as a chart' }).click()
  await expect(attempts.getByRole('img')).toBeVisible()
})

test('each read of the overview fails alone', async ({ page, api }) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api)
  const root = `/api/v1/function-apps/${id}`
  const reads = [
    [`${root}/usage`, 'No counts now.'],
    [`${root}/revisions`, 'No releases now.'],
    ['/api/v1/resource-deployments', 'No deployment now.'],
    [`/api/v1/resource-groups/${group.id}/connections`, 'No connections now.'],
    ['/api/v1/audit-records/resource', 'No activity now.'],
  ] as const
  for (const [path, detail] of reads) api.on('GET', path, () => problem(503, detail))
  await page.goto(address)
  const main = page.getByRole('main')
  await expect(main.getByRole('region', { name: 'Handlers' })).toContainText('create-order')
  await expect(main.getByRole('region', { name: 'Live release' })).toContainText(
    'shop/fn-shop-jobs',
  )
  await expect(main).toContainText('The counts could not be read.')
  // A failed update would be missing here, so the page must not only say "Ready".
  await expect(main).toContainText('The releases could not be read. No releases now.')
  await expect(main).toContainText('The state of the deployment could not be read.')
  await expect(main.getByRole('region', { name: 'Uses' }).getByRole('alert')).toBeVisible()
  await expect(
    main.getByRole('region', { name: 'Recent changes' }).getByRole('alert'),
  ).toBeVisible()
})

test('releases that cannot be read are no proof that a function has no secrets', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api, [broken(1)])
  let failing = true
  api.on('GET', `/api/v1/function-apps/${id}/revisions`, () =>
    failing ? problem(503, 'No releases now.') : { body: state.releases },
  )
  await page.goto(address)
  const main = page.getByRole('main')
  const uses = main.getByRole('region', { name: 'Uses' })
  await expect(main.getByRole('region', { name: 'Handlers' })).toContainText(
    'The handlers are not known',
  )
  await expect(uses).toContainText('It is not known yet which secrets it uses.')
  await expect(uses).not.toContainText('no other resource')
  failing = false
  await main.getByRole('button', { name: 'Try again' }).click()
  await expect(uses).toContainText('This function uses no other resource.')
  await expect(main).toContainText('Release 1 did not start.')
})

test('a new state reads the releases at once, and a failed read keeps those shown', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const next = functionRelease(id, 5, [httpHandler('create-order')], { type: 'provisioning' })
  const { state, address } = shopJobs(api, [next, broken(4, 'Kept message.')])
  const main = page.getByRole('main')
  await page.goto(address)
  await expect(main).toContainText('Creating')
  // The newest release fails: the function changes first, and then the page asks for the releases.
  state.releases = [broken(5, 'New message.'), broken(4)]
  state.app = functionApp(id, group, state.releases, { name: 'shop-jobs' })
  await expect(main).toContainText('New message.', { timeout: 10_000 })
  api.on('GET', `/api/v1/function-apps/${id}/revisions`, () => problem(503, 'No releases now.'))
  state.app = functionApp(id, group, state.releases, { name: 'shop-jobs', status: 'Updating' })
  await expect(main).toContainText('What the page says about them may be out of date.', {
    timeout: 30_000,
  })
  await expect(main).toContainText('New message.')
})

test('the counts stay when the hour changes while they cannot be read', async ({ page, api }) => {
  memberOf(api, alpha)
  // Before the page opens, so that the hour of the counts and of the page is the same.
  const nextHour = Math.ceil(Date.now() / 3600000) * 3600000
  const { address } = shopJobs(api, [live], { usage: shopUsage(live) })
  await page.clock.setFixedTime(nextHour - 5000)
  await page.goto(address)
  const attempts = page.getByRole('region', { name: 'Attempts by hour' }).first()
  await expect(attempts.getByRole('img')).toBeVisible()
  api.on('GET', `/api/v1/function-apps/${id}/usage`, () => problem(503, 'No counts now.'))
  await page.clock.setFixedTime(nextHour + 5000)
  // The page reads the clock every ten seconds, and a new hour asks for the counts at once.
  await expect(attempts).toContainText('The counts shown may be out of date.', { timeout: 15_000 })
  await expect(attempts.getByRole('img')).toBeVisible()
  await expect(page.getByRole('region', { name: 'Handlers' })).toContainText('failed attempts')
})

test('a function that is being deleted shows no address and no next run', async ({ page, api }) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api)
  state.app = functionApp(id, group, [live], { name: 'shop-jobs', status: 'Deleting' })
  await page.goto(address)
  const main = page.getByRole('main')
  const handlers = main.getByRole('region', { name: 'Handlers' })
  await expect(main).toContainText('This function is being deleted.')
  await expect(handlers).toContainText('nightly-report')
  await expect(handlers).toContainText('It is not live, so nothing starts them now.')
  await expect(handlers).not.toContainText('https://')
  await expect(handlers).not.toContainText('Next:')
  await expect(main.getByRole('region', { name: 'Live release' })).toContainText(
    'No release is live',
  )
})

test('an interrupted read keeps the function with a notice, and "Try again" removes it', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api, [
    functionRelease(id, 5, Object.values(shopHandlers), { type: 'provisioning' }),
    live,
  ])
  await page.goto(address)
  await expect(page.getByRole('main')).toContainText('Updating')
  let broken = true
  api.on('GET', `/api/v1/function-apps/${id}`, () =>
    broken
      ? problem(503, 'The service is unavailable.')
      : {
          body: {
            functionApp: state.app,
            activeRevision: live,
            pendingRevision: null,
            publicUrl: null,
          },
        },
  )
  const notice = page.getByText('The function shown may be out of date.')
  await expect(notice).toBeVisible({ timeout: 10_000 })
  await expect(page.getByRole('region', { name: 'Handlers' })).toContainText('create-order')
  broken = false
  await page.getByRole('button', { name: 'Try again' }).click()
  await expect(notice).toHaveCount(0)
})

test('a deployment that fails is explained, and may be retried by those who may write', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const failing = {
    status: 'Failed',
    failureCode: 'TargetUnavailable',
    failedAttempts: 2,
    retryable: true,
    retryNotBeforeUtc: '2099-01-01T00:00:00Z',
  }
  const { state, address } = shopJobs(api, [live], { deployment: failing })
  api.on('POST', `/api/v1/resource-deployments/${id}-deployment/retry`, () => {
    state.deployment = {}
    return {
      status: 202,
      body: operation('pole/function-app', state.app, group.id, placement(id, group)).deployment,
    }
  })
  await page.goto(address)
  await expect(page.getByRole('main')).toContainText('The last attempt failed: TargetUnavailable.')
  await page.getByRole('button', { name: 'Retry deployment' }).click()
  await expect(page.getByText('TargetUnavailable')).toHaveCount(0)
})

test('a reader of one group sees the function, but no action and no promise of one', async ({
  page,
  api,
}) => {
  groupMemberOf(api, alpha, { [group.id]: 'Viewer' })
  const { address } = shopJobs(api, [live], {
    deployment: {
      status: 'Failed',
      failureCode: 'TargetUnavailable',
      failedAttempts: 2,
      retryable: true,
    },
  })
  await page.goto(address)
  const main = page.getByRole('main')
  await expect(main).toContainText('The last attempt failed: TargetUnavailable.')
  await expect(main.getByRole('button', { name: 'Retry deployment' })).toHaveCount(0)
  await expect(main.getByText(/Run now|New function|Configuration/)).toHaveCount(0)
})

test('an unknown function says that it does not exist', async ({ page, api }) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api)
  api.on('GET', `/api/v1/function-apps/${id}`, () => problem(404, 'Not found.'))
  await page.goto(address)
  await expect(
    page.getByRole('main').getByRole('link', { name: 'Functions' }).first(),
  ).toBeVisible()
  await expect(page.getByRole('main')).toContainText('This function was not found in Alpha')
  await expect(page.getByRole('main')).not.toContainText('create-order')
})

test('a timer whose schedule has no simple words shows its expression and its zone', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const release = functionRelease(id, 1, [timerHandler('odd', '*/7 2-5 * * 1')])
  const { address } = shopJobs(api, [release])
  await page.goto(address)
  const handlers = page.getByRole('region', { name: 'Handlers' })
  await expect(handlers).toContainText('*/7 2-5 * * 1')
  await expect(handlers).toContainText('The schedule is in UTC. Next:')
})
