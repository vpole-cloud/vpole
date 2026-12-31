// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { groupAccessFor } from '../src/test/permissionCatalog'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import {
  functionApp,
  functionPages,
  functionRun,
  functionRelease,
  httpHandler,
  shopHandlers,
  shopRuns,
  shopUsage,
  timerHandler,
  type Release,
} from './support/functions'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { operation, placement, resourceGroup } from './support/resources'
import { ada, alpha, groupMemberOf, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const id = 'fn-shop-jobs'
const live = functionRelease(id, 4, Object.values(shopHandlers))
const broken = (number: number, message = 'The container answered nothing.') =>
  functionRelease(id, number, [httpHandler('create-order')], {
    type: 'failed',
    failure: { code: 'readiness', message, reason: null },
  })
const deadline =
  'Function revision did not become ready before the activation deadline (30 seconds).'
/** A release that did not start in time, with what Kubernetes said about it. */
const notStarted = (number: number, reason: string | null) =>
  functionRelease(id, number, [httpHandler('create-order')], {
    type: 'failed',
    failure: { code: 'activation', message: deadline, reason },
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
    await page.clock.install({ time: '2026-12-27T23:00:00Z' })
    await page.goto(address)
    const handler = page.getByRole('region', { name: 'Handlers' }).getByRole('listitem')
    await expect(handler).toContainText('Every Sunday at 23:30 UTC. Next: Mon, Dec 28, 01:30')
    await expect(handler).toContainText('your time')
    await page.clock.fastForward('31:00')
    await expect(handler).toContainText('Next: Mon, Jan 4, 01:30')
  })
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

test('Overview and Deployments say why a release did not start', async ({ page, api }) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api, [notStarted(5, 'ImagePullBackOff'), live])
  await page.goto(address)
  const main = page.getByRole('main')
  await expect(main).toContainText(
    'Release 5 did not start. Release 4 stays live. The image could not be pulled from its registry.',
  )
  await expect(main).toContainText(deadline)
  await expect(main).not.toContainText('The release could not become live.')
  await expect(main).not.toContainText('ImagePullBackOff')
  await page.goto(`${address}/deployments`)
  await expect(page.getByTestId('release-5')).toContainText('The image could not be pulled')
  await expect(page.getByTestId('release-5')).toContainText(deadline)

  // Without an answer of the cluster the page blames nothing.
  state.releases = [notStarted(5, null), live]
  await page.reload()
  await expect(page.getByTestId('release-5')).toContainText('The release could not become live.')
  await expect(page.getByTestId('release-5')).toContainText(deadline)
})

test('Runs say why the function did not start, and show the message of a container as it came', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const failed = (name: string, message: string, reason: string | null) =>
    functionRun(name, live, shopHandlers.report, 540, 'Failed', {
      attemptStartedAtUtc: null,
      error: { code: 'activation_failed', message, reason },
    })
  const { address } = shopJobs(api, [live], {
    runs: [
      failed('run-stopped', deadline, 'CrashLoopBackOff'),
      failed('run-unknown', deadline, null),
      failed('run-tenant', 'reason: ErrImagePull', null),
    ],
  })
  await page.goto(`${address}/runs`)
  const stopped = page.getByTestId('run-run-stopped')
  await expect(stopped).toContainText(
    'The function did not start. The container stopped before it was ready.',
  )
  await expect(stopped).not.toContainText('deadline')
  await expect(page.getByTestId('run-run-unknown')).toContainText(deadline)
  await expect(page.getByTestId('run-run-tenant')).toContainText('reason: ErrImagePull')
  await expect(page.getByTestId('run-run-tenant')).not.toContainText('could not be pulled')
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
  await page.clock.install()
  await page.goto(address)
  await expect(main).toContainText('Creating')
  // The newest release fails. The page reads the function every 2.5 seconds, and the releases only every 5.
  state.releases = [broken(5, 'New message.'), broken(4)]
  state.app = functionApp(id, group, state.releases, { name: 'shop-jobs' })
  await page.clock.runFor(2500)
  await expect(main).toContainText('New message.')
  api.on('GET', `/api/v1/function-apps/${id}/revisions`, () => problem(503, 'No releases now.'))
  state.app = functionApp(id, group, state.releases, { name: 'shop-jobs', status: 'Updating' })
  await page.clock.runFor(20000)
  await expect(main).toContainText('What the page says about them may be out of date.')
  await expect(main).toContainText('New message.')
})

test('the counts stay when the hour changes while they cannot be read', async ({ page, api }) => {
  memberOf(api, alpha)
  // Before the page opens, so that the hour of the counts and of the page is the same.
  const nextHour = Math.ceil(Date.now() / 3600000) * 3600000
  const { address } = shopJobs(api, [live], { usage: shopUsage(live) })
  await page.clock.install({ time: nextHour - 5000 })
  await page.goto(address)
  const attempts = page.getByRole('region', { name: 'Attempts by hour' }).first()
  await expect(attempts.getByRole('img')).toBeVisible()
  api.on('GET', `/api/v1/function-apps/${id}/usage`, () => problem(503, 'No counts now.'))
  // Less than the minute between two reads, so only the new hour can ask for the counts.
  await page.clock.fastForward(10000)
  await expect(attempts).toContainText('The counts shown may be out of date.')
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
  await page.goto(`${address}/deployments`)
  await expect(page.getByTestId('release-4')).toContainText('Not live')
})

test('releases that cannot be read are reported once on Deployments', async ({ page, api }) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api)
  api.on('GET', `/api/v1/function-apps/${id}/revisions`, () => problem(503, 'No releases now.'))
  await page.goto(`${address}/deployments`)
  await expect(page.getByText('No releases now.')).toHaveCount(1)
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
  await expect(main.getByRole('button', { name: 'More actions' })).toHaveCount(0)
  await expect(main.getByText(/Run now|New function/)).toHaveCount(0)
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

const old = functionRelease(id, 3, Object.values(shopHandlers), {
  type: 'retired',
  readyAtUtc: live.createdAtUtc,
})
const retryOf = (run: string) => `/api/v1/function-apps/${id}/invocations/${run}:retry`

for (const theme of ['light', 'dark'] as const)
  test(`runs and deployments are readable and as wide as the screen, ${theme}`, async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    const text = 'y'.repeat(700)
    const failed = broken(5, text)
    const runs = [
      ...shopRuns(live, old),
      functionRun('run-long', live, shopHandlers.report, 5000, 'Failed', {
        error: { code: 'x', message: text, reason: null },
      }),
    ]
    const { address } = shopJobs(api, [failed, live, old], { runs })
    await useTheme(page, theme)
    for (const section of ['runs', 'deployments']) {
      await page.goto(`${address}/${section}`)
      const main = page.getByRole('main')
      if (section === 'runs') await expect(page.getByTestId('run-run-long')).toBeVisible()
      else
        for (const button of await main.getByRole('button', { name: /^Details/ }).all())
          await button.click()
      for (const size of [mobile, desktop]) {
        await page.setViewportSize(size)
        await expectFitsViewport(page)
        await expectReadableText(main)
      }
    }
  })

test('runs say their result, their schedule and why some cannot be retried', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [live, old], { runs: shopRuns(live, old) })
  await page.goto(`${address}/runs`)
  const run = (name: string) => page.getByTestId(`run-run-${name}`)
  await expect(run('running')).toContainText('Runningsince')
  await expect(run('stock-ok')).toContainText('Every hour, in UTC.')
  await expect(run('stock-ok')).toContainText('in 38 s')
  await expect(run('retrying')).toContainText('attempt 2 of 3 failed, next at')
  await expect(run('retrying')).toContainText('The supplier did not answer in 30 s.')
  await expect(run('skipped')).toContainText('the timer allows one run at a time')
  await expect(run('late')).toContainText('2 planned times passed without a run.')
  await expect(run('failed').getByRole('button', { name: 'Retry run' })).toBeVisible()
  await expect(run('replaced')).toContainText('Release 3 is not live')
  await expect(page.getByRole('button', { name: 'Retry run' })).toHaveCount(1)
})

test('"Failed only" stays in the address, and a retried run leaves the list', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api, [live, old], { runs: shopRuns(live, old) })
  api.on('POST', retryOf('run-failed'), () => {
    state.runs = state.runs!.map((run) =>
      run.id === 'run-failed'
        ? functionRun(run.id, live, shopHandlers.report, 540, 'RetryScheduled', {
            attemptNumber: 3,
            error: { code: 'manual_retry', message: 'Queued.', reason: null },
          })
        : run,
    )
    return { status: 202, body: { invocationId: 'run-failed', nextAttemptNumber: 4 } }
  })
  await page.goto(`${address}/runs`)
  const rows = page.getByTestId(/^run-run-/)
  await expect(rows).toHaveCount(7)
  await page.getByRole('checkbox', { name: 'Failed only' }).click()
  await expect(page).toHaveURL(/failedOnly=true/)
  await expect(rows).toHaveCount(2)
  await page.reload()
  await expect(page.getByRole('checkbox', { name: 'Failed only' })).toBeChecked()
  await expect(rows).toHaveCount(2)

  // By keyboard: the question starts on Cancel.
  await page.getByRole('button', { name: 'Retry run' }).focus()
  await page.keyboard.press('Enter')
  const question = page.getByRole('dialog', { name: 'Retry this run of nightly-report?' })
  await expect(question).toContainText('can happen a second time')
  await expect(question.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await page.keyboard.press('Tab')
  await page.keyboard.press('Enter')
  await expect(question).toHaveCount(0)
  await expect(rows).toHaveCount(1)
  await expect(page.getByRole('main')).toContainText(
    'vPole accepted the retry of the run of nightly-report',
  )
  await expect(page.getByRole('region', { name: 'Runs', exact: true }).first()).toBeFocused()

  await page.goBack()
  await expect(rows).toHaveCount(7)
  await expect(page.getByTestId('run-run-failed')).toContainText('Retry requested')
})

for (const [code, text, final] of [
  ['not-retryable', 'This run is not failed any more', true],
  ['revision-not-active', 'The release of this run is not live any more', true],
  ['timer-not-active', 'The timer of this run is not active any more', true],
  ['concurrency-forbidden', 'Another run of this timer is not finished', false],
  ['timer-changed', 'It changed at the same moment', false],
  ['app-changed', 'It changed at the same moment', false],
  ['changed', 'It changed at the same moment', false],
  ['not-found', 'vPole does not keep this run any more', true],
] as const)
  test(`a refused retry is explained and the list is read again: ${code}`, async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    const { address } = shopJobs(api, [live, old], { runs: shopRuns(live, old) })
    api.on('POST', retryOf('run-failed'), () => {
      const status = code === 'not-found' ? 404 : 409
      const answer = problem(status, '')
      return {
        ...answer,
        body: { status, title: 'Server title', code: `function-apps.invocation.${code}` },
      }
    })
    await page.goto(`${address}/runs`)
    await page.getByRole('button', { name: 'Retry run' }).click()
    const reads = () =>
      api.requests.filter(({ method, path }) => method === 'GET' && path.endsWith('/invocations'))
        .length
    const before = reads()
    const question = page.getByRole('dialog')
    await question.getByRole('button', { name: 'Retry run' }).click()
    await expect(question).toContainText(text)
    await expect(question).not.toContainText('Server title')
    await expect(question.getByRole('button', { name: 'Retry run' })).toBeEnabled({
      enabled: !final,
    })
    await expect.poll(reads).toBeGreaterThan(before)
  })

test('the notice of a retry goes away when the run fails again, and the run can be retried again', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api, [live], {
    runs: [functionRun('run-1', live, shopHandlers.report, 540, 'Failed', { attemptNumber: 3 })],
  })
  const next = (runState: 'Dispatching' | 'Failed', attemptNumber: number, code: string) => {
    state.runs = [
      functionRun('run-1', live, shopHandlers.report, 540, runState, {
        attemptNumber,
        error: { code, message: `Message of ${code}.`, reason: null },
      }),
    ]
  }
  api.on('POST', retryOf('run-1'), () => {
    next('Dispatching', 4, 'manual_retry')
    return { status: 202, body: { invocationId: 'run-1', nextAttemptNumber: 4 } }
  })
  await page.clock.install()
  await page.goto(`${address}/runs`)
  const row = page.getByTestId('run-run-1')
  const accepted = page.getByText('vPole accepted the retry')
  await row.getByRole('button', { name: 'Retry run' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Retry run' }).click()
  await expect(row).toContainText('Startingattempt 4')
  await expect(row).not.toContainText('Message of')
  await expect(accepted).toBeVisible()
  next('Failed', 4, 'timeout')
  await page.clock.runFor(5000)
  await expect(row).toContainText('after 4 attempts')
  await expect(row).toContainText('Message of timeout.')
  await expect(accepted).toHaveCount(0)
  await expect(row.getByRole('button', { name: 'Retry run' })).toBeVisible()
})

test('a list that cannot be read after a retry does not offer the same retry again', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [live], { runs: shopRuns(live, old) })
  api.on('POST', retryOf('run-failed'), () => {
    api.on('GET', `/api/v1/function-apps/${id}/invocations`, () => problem(503, 'No runs now.'))
    return { status: 202, body: { invocationId: 'run-failed', nextAttemptNumber: 4 } }
  })
  await page.goto(`${address}/runs?failedOnly=true`)
  await page.getByRole('button', { name: 'Retry run' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Retry run' }).click()
  const main = page.getByRole('main')
  await expect(main).toContainText('No runs now.')
  await expect(main).toContainText('comes back only if it fails again')
  await expect(page.getByTestId('run-run-failed')).toBeVisible()
  await expect(main.getByRole('button', { name: 'Retry run' })).toHaveCount(0)
})

for (const [what, answer] of [
  ['without an answer', undefined],
  ['that a gateway answers with 504', 504],
] as const)
  test(`a retry ${what} says that it may be accepted`, async ({ page, api }) => {
    memberOf(api, alpha)
    const { address } = shopJobs(api, [live], { runs: shopRuns(live, old) })
    await page.goto(`${address}/runs`)
    await page.route('**/invocations/*:retry', (route) =>
      answer
        ? route.fulfill({ status: answer, body: '<html>Gateway Timeout</html>' })
        : route.abort(),
    )
    await page.getByRole('button', { name: 'Retry run' }).click()
    const question = page.getByRole('dialog')
    await question.getByRole('button', { name: 'Retry run' }).click()
    await expect(question).toContainText('the retry may be accepted already')
    await expect(question).not.toContainText('html')
    await expect(question.getByRole('button', { name: 'Retry run' })).toBeEnabled()
  })

test('a final refusal leaves the focus on the page when its button is gone', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api, [live], {
    runs: [functionRun('run-1', live, shopHandlers.report, 540, 'Failed')],
  })
  api.on('POST', retryOf('run-1'), () => {
    state.runs = [functionRun('run-1', live, shopHandlers.report, 540, 'Succeeded')]
    return {
      ...problem(409, ''),
      body: { status: 409, title: 'Refused', code: 'function-apps.invocation.not-retryable' },
    }
  })
  await page.goto(`${address}/runs`)
  await page.getByRole('button', { name: 'Retry run' }).click()
  const question = page.getByRole('dialog')
  await question.getByRole('button', { name: 'Retry run' }).click()
  await expect(question).toContainText('This run is not failed any more')
  await expect(page.getByTestId('run-run-1')).toContainText('Succeeded')
  await question.getByRole('button', { name: 'Cancel' }).click()
  await expect(page.getByRole('region', { name: 'Runs', exact: true }).first()).toBeFocused()
})

test('a list without failed runs says how long vPole keeps a run', async ({ page, api }) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [live], {
    runs: [functionRun('run-1', live, shopHandlers.stock, 60, 'Succeeded')],
  })
  await page.goto(`${address}/runs?failedOnly=true`)
  const main = page.getByRole('main')
  await expect(main).toContainText('No run that vPole keeps has finally failed.')
  await expect(main).toContainText('vPole keeps a finished run for 7 days and then removes it.')
})

test('a reader without the permission for logs sees which one is missing, and nothing is asked', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  // No built-in role is without it, so the answer about the access is made by hand.
  const access = groupAccessFor(alpha.id, { [group.id]: 'Viewer' })
  const { groups } = access.resourceGroups
  api.json('GET', `/api/v1/tenants/${alpha.id}/access`, {
    ...access,
    resourceGroups: {
      all: [],
      groups: { [group.id]: groups[group.id].filter((id) => id !== 'pole/functions.logs.read') },
    },
  })
  const { address } = shopJobs(api, [live], { runs: shopRuns(live, old) })
  await page.goto(`${address}/runs`)
  await expect(page.getByRole('main')).toContainText('pole/functions.logs.read')
  expect(api.requests.some(({ path }) => path.endsWith('/invocations'))).toBe(false)
})

test('runs of a function without a timer say so, and older runs stay', async ({ page, api }) => {
  memberOf(api, alpha)
  const release = functionRelease(id, 4, [httpHandler('create-order')])
  const { state, address } = shopJobs(api, [release, old])
  await page.goto(`${address}/runs`)
  const main = page.getByRole('main')
  await expect(main).toContainText('No runs yet')
  await expect(main).toContainText('Release 4 has no timer, and only a timer makes runs.')
  await page.getByRole('checkbox', { name: 'Failed only' }).click()
  await expect(main).toContainText('Release 4 has no timer, and only a timer makes runs.')
  state.runs = [functionRun('run-old', old, shopHandlers.report, 1440, 'Failed')]
  await page.reload()
  await expect(page.getByTestId('run-run-old')).toContainText('Release 3 is not live')
  await expect(main).not.toContainText('has no timer')
})

test('a viewer sees the runs, but no action and no reason about it', async ({ page, api }) => {
  groupMemberOf(api, alpha, { [group.id]: 'Viewer' })
  const { address } = shopJobs(api, [live, old], { runs: shopRuns(live, old) })
  await page.goto(`${address}/runs`)
  await expect(page.getByTestId('run-run-failed')).toContainText('after 3 attempts')
  await expect(page.getByRole('button', { name: 'Retry run' })).toHaveCount(0)
  await expect(page.getByText('cannot be retried')).toHaveCount(0)
})

test('an interrupted read keeps the runs with a notice', async ({ page, api }) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api, [live, old], { runs: shopRuns(live, old) })
  await page.goto(`${address}/runs`)
  await expect(page.getByTestId('run-run-failed')).toBeVisible()
  api.on('GET', `/api/v1/function-apps/${id}/invocations`, () => problem(503, 'Unavailable.'))
  await expect(page.getByText('The runs shown may be out of date.')).toBeVisible({
    timeout: 10_000,
  })
  await expect(page.getByTestId('run-run-failed')).toBeVisible()
})

test('deployments name what a release changed, why it failed, and no value', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const now = functionRelease(id, 4, Object.values(shopHandlers), undefined, {
    configuration: {
      environmentVariables: { LEVEL: 'private-value' },
      secretReferences: { TOKEN: { secretId: 'secret-shop', secret: 'shop-token', key: 'token' } },
    },
  })
  const { address } = shopJobs(api, [broken(5), now, old])
  await page.goto(`${address}/deployments`)
  const release = (number: number) => page.getByTestId(`release-${number}`)
  await expect(release(5)).toContainText('Failed')
  await expect(release(5)).toContainText('The container did not become ready.')
  await expect(release(5)).toContainText('The container answered nothing.')
  await expect(release(4)).toContainText('Image 1.4.0, new variable LEVEL and 1 more change')
  await expect(release(4)).toContainText('Live')
  await expect(release(3)).toContainText('Replaced')
  await release(4).getByRole('button', { name: 'Details' }).focus()
  await page.keyboard.press('Enter')
  await expect(release(4)).toContainText('registry.example.com/shop/fn-shop-jobs:1.4.0')
  await expect(release(4)).toContainText('nightly-report: 0 3 * * *. Every day at 03:00 UTC.')
  await expect(release(4)).toContainText('Changes since release 3')
  await expect(release(4)).toContainText('new variable TOKEN')
  await expect(page.getByText('private-value')).toHaveCount(0)
  await release(4).getByRole('button', { name: 'Hide details' }).click()
  await expect(release(4)).not.toContainText('nightly-report')
})

const removal = '/api/v1/function-apps/shop-jobs'
const usedDatabase = (name: string) => ({
  id: name,
  name,
  source: { resourceType: 'pole/function-app', resourceId: id, name: 'shop-jobs' },
  destination: { resourceType: 'pole/postgresql', resourceId: 'pg-orders', name: 'orders' },
})
const openDeletion = async (page: Page) => {
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete function' }).click()
  return page.getByRole('dialog', { name: 'Delete shop-jobs?' })
}

for (const theme of ['light', 'dark'] as const)
  test(`the deletion dialog is readable and fits the screen, ${theme}`, async ({ page, api }) => {
    memberOf(api, alpha)
    const { address } = shopJobs(api, [live], {
      deletion: {
        confirmation: 'reviewed',
        visible: Array.from({ length: 12 }, (_, index) =>
          usedDatabase(`${'orders-data-'.repeat(4)}${index}`),
        ),
        hiddenCount: 3,
      },
    })
    await useTheme(page, theme)
    await page.goto(address)
    const dialog = await openDeletion(page)
    await expect(dialog).toContainText('and 3 connections in groups you cannot see.')
    for (const size of [mobile, desktop]) {
      await page.setViewportSize(size)
      await expectFitsViewport(page)
      await expectReadableText(dialog)
    }
  })

test('a function is deleted by keyboard on a phone, at the release and with the list that the page showed', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  await page.setViewportSize(mobile)
  const { state, address } = shopJobs(api, [live], {
    deletion: { confirmation: 'reviewed', visible: [usedDatabase('orders-data')], hiddenCount: 0 },
  })
  api.on('DELETE', removal, () => {
    state.app = functionApp(id, group, [live], { name: 'shop-jobs', status: 'Deleting' })
    return { status: 202, body: { functionAppId: id } }
  })
  await page.clock.install()
  await page.goto(address)
  const actions = page.getByRole('button', { name: 'More actions' })
  await actions.focus()
  await page.keyboard.press('Enter')
  await expect(page.getByRole('menuitem', { name: 'Deploy again' })).toBeFocused()
  await page.keyboard.press('ArrowDown')
  await expect(page.getByRole('menuitem', { name: 'Delete function' })).toBeFocused()
  await page.keyboard.press('Enter')
  const dialog = page.getByRole('dialog', { name: 'Delete shop-jobs?' })
  await expect(dialog).toContainText('Its calls and timers stop at once.')
  await expect(dialog).toContainText('orders-data · shop-jobs → orders')
  // The focus begins on "Cancel", so Enter alone deletes nothing.
  await expect(dialog.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await page.keyboard.press('Tab')
  await page.keyboard.press('Enter')
  await expect(page.getByRole('main')).toContainText('This function is being deleted.')
  await expect(dialog).toHaveCount(0)
  await expect(actions).toHaveCount(0)
  const [sent, ...more] = api.requestsTo('DELETE', removal)
  expect(more).toHaveLength(0)
  expect(sent.headers['if-match']).toBe(`"${id}.4"`)
  expect(sent.query.get('confirmedConnections')).toBe('reviewed')

  await page.reload()
  await expect(page.getByRole('main')).toContainText('This function is being deleted.')
  await expect(actions).toHaveCount(0)
  api.on('GET', `/api/v1/function-apps/${id}`, () => problem(404, 'Not found.'))
  await page.clock.runFor(2500)
  await expect(page.getByRole('main')).toContainText('was deleted')
})

test('a changed list or a new release is shown before the function is deleted', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { state, address } = shopJobs(api, [live], {
    deletion: { confirmation: 'first', visible: [usedDatabase('orders-data')], hiddenCount: 0 },
  })
  const refuse = (status: number, code: string) => ({
    ...problem(status, ''),
    body: { status, title: 'Server title', code: `function-apps.${code}` },
  })
  api.on('DELETE', removal, ({ headers, query }) => {
    if (query.get('confirmedConnections') !== 'second') {
      state.deletion = {
        confirmation: 'second',
        visible: [usedDatabase('orders-data'), usedDatabase('reports-data')],
        hiddenCount: 0,
      }
      return refuse(409, 'connections-not-confirmed')
    }
    if (headers['if-match'] !== `"${id}.5"`) {
      state.releases = [broken(5), live]
      state.app = functionApp(id, group, state.releases, { name: 'shop-jobs' })
      return refuse(412, 'version-changed')
    }
    return { status: 202, body: { functionAppId: id } }
  })
  await page.goto(address)
  const dialog = await openDeletion(page)
  const confirm = dialog.getByRole('button', { name: 'Delete function' })
  await confirm.click()
  await expect(dialog).toContainText('Its connections changed, so nothing was deleted.')
  await expect(dialog).toContainText('reports-data')
  await confirm.click()
  await expect(dialog).toContainText('The function got a new release')
  await expect(dialog).not.toContainText('Server title')
  await expect(page.getByRole('main')).toContainText('Release 5 did not start')
  await confirm.click()
  await expect(dialog).toHaveCount(0)
  expect(api.requestsTo('DELETE', removal)).toHaveLength(3)
})

test('a secret binding that Git owns is explained, and the function stays', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api)
  api.on('DELETE', removal, () => ({
    ...problem(409, ''),
    body: {
      status: 409,
      title: 'Server title',
      code: 'function-apps.secret-bindings-removal-required',
    },
  }))
  await page.goto(address)
  const dialog = await openDeletion(page)
  await expect(dialog).toContainText('It has no connections.')
  await dialog.getByRole('button', { name: 'Delete function' }).click()
  await expect(dialog).toContainText('Remove that binding in the Git repository first')
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'More actions' })).toBeVisible()
})

test('without its connections a function cannot be deleted, and they can be read again', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { address } = shopJobs(api)
  api.on('GET', `${removal}/deletion`, () => problem(503, 'Busy.'))
  await page.goto(address)
  const dialog = await openDeletion(page)
  await expect(dialog).toContainText('Unable to load its connections. Busy.')
  await expect(dialog.getByRole('button', { name: 'Delete function' })).toBeDisabled()
  api.json('GET', `${removal}/deletion`, { confirmation: null, visible: [], hiddenCount: 0 })
  await dialog.getByRole('button', { name: 'Retry connections' }).click()
  await expect(dialog).toContainText('It has no connections.')
  await expect(dialog.getByRole('button', { name: 'Delete function' })).toBeEnabled()
})

test('a function that Git manages can be deployed again and not deleted', async ({ page, api }) => {
  memberOf(api, alpha)
  const gitOps = {
    sourceId: 'source-1',
    sourceUrl: 'https://git.example.com/shop',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  const { address } = shopJobs(api, [live], {
    app: functionApp(id, group, [live], { name: 'shop-jobs', gitOps }),
  })
  await page.goto(address)
  await page.getByRole('button', { name: 'More actions' }).click()
  await expect(page.getByRole('menuitem')).toHaveText(['Deploy again'])
  await page.keyboard.press('Enter')
  await expect(page.getByRole('dialog')).toContainText(
    'A Git plan that includes this function and waits for approval becomes outdated',
  )
})
