// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { TimerTrigger } from '../src/modules/functions/types'
import { accessFor } from '../src/test/permissionCatalog'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import {
  functionApp,
  functionPages,
  functionRelease,
  functionRun,
  httpHandler,
  startedRun,
  timerHandler,
  type RunFixture,
} from './support/functions'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { member } from './support/members'
import { resourceGroup } from './support/resources'
import { ada, alpha, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const id = 'fn-shop-jobs'
const person = { userId: 'user-ada', email: 'ada@example.com' }
const report = (trigger: Partial<TimerTrigger> = {}) =>
  timerHandler('nightly-report', '0 3 * * *', trigger)
const released = (trigger: Partial<TimerTrigger> = {}) =>
  functionRelease(id, 4, [httpHandler('create-order'), report(trigger)])
const live = released()
const command = '/api/v1/function-apps/shop-jobs/handlers/nightly-report:run'

const shopJobs = (
  api: FakePoleApi,
  {
    release = live,
    runs = [],
    role = 'Owner',
    ...changes
  }: {
    release?: typeof live
    runs?: RunFixture[]
    role?: 'Owner' | 'Member' | 'Viewer'
  } & Parameters<typeof functionApp>[3] = {},
) => {
  memberOf(api, { ...alpha, role })
  api.json('GET', `/api/v1/tenants/${alpha.id}/members`, [
    { ...member('m-ada', person.email, 'Owner'), userId: person.userId },
  ])
  return functionPages(api, group, {
    app: functionApp(id, group, [release], { name: 'shop-jobs', ...changes }),
    releases: [release],
    runs,
  })
}
const refused = (status: number, code: string) => ({
  status,
  headers: { 'Content-Type': 'application/problem+json' },
  body: { status, title: 'Server title', code },
})
const button = (page: Page) => page.getByRole('button', { name: 'Run now: nightly-report' })
const question = (page: Page) => page.getByRole('dialog', { name: 'Run nightly-report now?' })
const confirm = (page: Page) =>
  question(page).getByRole('button', { name: 'Run now', exact: true }).click()
const sentKeys = (api: FakePoleApi) =>
  api.requests
    .filter(({ method, path }) => method === 'POST' && path === command)
    .map(({ body }) => (body as { idempotencyKey: string }).idempotencyKey)

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('a timer is run by keyboard, and Runs names the person', async ({ page, api }) => {
  const { state, address } = shopJobs(api)
  api.on('POST', command, () => {
    state.runs = [startedRun('by-hand', live, report(), 0, 'Pending', person)]
    return { status: 202, body: { invocationId: 'by-hand' } }
  })
  await page.clock.install()
  await page.goto(address)
  await button(page).focus()
  await page.keyboard.press('Enter')
  await expect(question(page)).toContainText('Release 4 runs this handler once.')
  await expect(question(page)).toContainText('Planned runs are skipped until this run has ended.')
  await expect(question(page)).toContainText('up to 3 attempts in all, and waits 30 s to 1 min')
  await expect(question(page)).toContainText('the run waits and starts when it can')
  await expect(question(page).getByRole('button', { name: 'Cancel' })).toBeFocused()
  await page.keyboard.press('Tab')
  await page.keyboard.press('Enter')

  const handlers = page.getByRole('region', { name: 'Handlers' })
  await expect(handlers).toContainText('vPole accepted the run of nightly-report.')
  await expect(handlers).toContainText('The run that ada started has not ended.')
  await expect(button(page)).toBeDisabled()
  // The button is off now, so the focus stays beside it and not at the start of the page.
  await expect(page.locator('.function-handlers__run')).toBeFocused()
  const [request] = api.requests.filter(({ path }) => path === command)
  expect(request.headers['if-match']).toBe(`"${id}.4"`)

  state.runs = [startedRun('by-hand', live, report(), 1, 'Succeeded', person)]
  await page.clock.runFor(5000)
  await expect(handlers).toContainText('The run of nightly-report has ended: succeeded in 38 s.')
  await expect(button(page)).toBeEnabled()
  await handlers.getByRole('link', { name: 'Show the runs' }).click()
  await expect(page.getByTestId('run-by-hand')).toContainText('Run now by ada')
  await expect(page.getByTestId('run-by-hand')).not.toContainText('Every day')
})

test('a timer that allows overlaps can run beside a planned run', async ({ page, api }) => {
  const release = released({
    concurrencyPolicy: 'Allow',
    retry: { maxAttempts: 1, backoffSeconds: [] },
  })
  const { state, address } = shopJobs(api, {
    release,
    runs: [functionRun('planned', release, report(), 0, 'Running')],
  })
  await page.goto(address)
  await button(page).click()
  await expect(question(page)).toContainText('Planned runs still start, also beside this one.')
  await expect(question(page)).toContainText('vPole does not try again')
  await page.keyboard.press('Escape')
  await expect(button(page)).toBeFocused()

  state.runs = [startedRun('by-hand', release, report(), 0, 'Running', person)]
  await page.reload()
  await expect(button(page)).toBeDisabled()
  await expect(button(page)).toHaveAccessibleDescription('The run that ada started has not ended.')
})

test('a timer that forbids overlaps waits for its planned run', async ({ page, api }) => {
  const { address } = shopJobs(api, {
    runs: [functionRun('planned', live, report(), 0, 'Running')],
  })
  await page.goto(address)
  await expect(button(page)).toBeDisabled()
  await expect(button(page)).toHaveAccessibleDescription(
    'A run has not ended, and this timer allows one at a time.',
  )
})

for (const [status, code, text, final] of [
  [404, 'not-found', 'This function does not exist any more.', true],
  [412, 'version-changed', 'another one has its name now', true],
  [404, 'handler.not-found', 'does not have this handler any more', true],
  [409, 'run.not-a-timer', 'has no timer in the live release any more', true],
  [409, 'run.no-active-revision', 'No release is live', true],
  [409, 'run.timer-not-active', 'This timer is not active any more', true],
  [409, 'run.concurrency-forbidden', 'Another run of this timer is not finished', false],
  [409, 'run.already-requested', 'A run that a person started is not finished', false],
] as const)
  test(`a refused run is explained and the page is read again: ${code}`, async ({ page, api }) => {
    const { address } = shopJobs(api)
    api.on('POST', command, () => refused(status, `function-apps.${code}`))
    await page.goto(address)
    await button(page).click()
    const reads = (path: string) =>
      api.requests.filter((request) => request.method === 'GET' && request.path.endsWith(path))
        .length
    const before = [reads('/invocations'), reads(id)]
    await confirm(page)
    await expect(question(page)).toContainText(text)
    await expect(question(page)).not.toContainText('Server title')
    await expect(question(page).getByRole('button', { name: 'Run now' })).toBeEnabled({
      enabled: !final,
    })
    await expect.poll(() => reads('/invocations')).toBeGreaterThan(before[0])
    await expect.poll(() => reads(id)).toBeGreaterThan(before[1])
    // The next question is a new request, so it starts without the old refusal.
    await question(page).getByRole('button', { name: 'Cancel' }).click()
    await button(page).click()
    await expect(question(page)).not.toContainText(text)
    await confirm(page)
    await expect.poll(() => new Set(sentKeys(api)).size).toBe(2)
  })

for (const [what, answer, text] of [
  [
    'a refusal',
    refused(404, 'function-apps.handler.not-found'),
    'nightly-report was not started. The function does not have this timer any more.',
  ],
  [
    'a lost answer',
    { status: 502, body: {} },
    'vPole did not answer, so the run of nightly-report may have started. The function does not have this timer any more.',
  ],
] as const)
  test(`Overview says what happened when the handler goes with its question: ${what}`, async ({
    page,
    api,
  }) => {
    const { address, state } = shopJobs(api)
    const next = functionRelease(id, 5, [httpHandler('create-order')])
    api.on('POST', command, () => {
      state.releases = [next]
      state.app = functionApp(id, group, [next], { name: 'shop-jobs' })
      return answer
    })
    await page.goto(address)
    await button(page).click()
    await confirm(page)
    const handlers = page.getByRole('region', { name: 'Handlers' })
    await expect(handlers.getByRole('alert')).toHaveText(text)
    await expect(question(page)).toHaveCount(0)
    await expect(handlers).toBeFocused()
  })

test('a question that was closed leaves nothing on Overview', async ({ page, api }) => {
  await page.clock.install()
  const { address, state } = shopJobs(api)
  api.on('POST', command, () => ({ status: 502, body: {} }))
  await page.goto(address)
  await button(page).click()
  await confirm(page)
  await expect(question(page)).toContainText('vPole did not answer')
  await question(page).getByRole('button', { name: 'Cancel' }).click()
  const next = functionRelease(id, 5, [httpHandler('create-order')])
  state.releases = [next]
  state.app = functionApp(id, group, [next], { name: 'shop-jobs' })
  await page.clock.runFor(30000)
  await expect(button(page)).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Handlers' }).getByRole('alert')).toHaveCount(0)
})

test('a question without a live release names none', async ({ page, api }) => {
  const { address, state } = shopJobs(api)
  const broken = functionRelease(id, 4, live.spec.handlers, {
    type: 'failed',
    failure: { code: 'readiness', message: 'The container answered nothing.', reason: null },
  })
  api.on('POST', command, () => {
    state.releases = [broken]
    state.app = functionApp(id, group, [broken], { name: 'shop-jobs' })
    return refused(409, 'function-apps.run.no-active-revision')
  })
  await page.goto(address)
  await button(page).click()
  await expect(question(page)).toContainText('Release 4 runs this handler once.')
  await confirm(page)
  await expect(question(page)).toContainText('The live release runs this handler once.')
  await expect(question(page)).toContainText('No release is live')
})

test('a press after a lost answer repeats the same request, also in a new question', async ({
  page,
  api,
}) => {
  const { address } = shopJobs(api)
  api.on('POST', command, () => ({ status: 202, body: { invocationId: 'by-hand' } }))
  await page.goto(address)
  const lost: string[] = []
  await page.route(`**${command}`, (route) => {
    lost.push((route.request().postDataJSON() as { idempotencyKey: string }).idempotencyKey)
    return lost.length === 1
      ? route.abort()
      : route.fulfill({ status: 504, body: '<html>Gateway Timeout</html>' })
  })
  await button(page).click()
  await confirm(page)
  await expect(question(page)).toContainText('the run may have started already')
  await confirm(page)
  await expect.poll(() => lost.length).toBe(2)
  await expect(question(page)).not.toContainText('html')
  await page.unroute(`**${command}`)
  await question(page).getByRole('button', { name: 'Cancel' }).click()
  await button(page).click()
  await expect(question(page)).toContainText('the run may have started already')
  await confirm(page)
  await expect(page.getByText('vPole accepted the run of nightly-report.')).toBeVisible()
  await button(page).click()
  await expect(question(page)).not.toContainText('may have started')
  await confirm(page)
  await expect.poll(() => sentKeys(api).length).toBe(2)
  const [repeated, next] = sentKeys(api)
  expect(lost).toEqual([repeated, repeated])
  expect(next).not.toBe(repeated)
})

test('nobody can run a timer without the permission or while the function is deleted', async ({
  page,
  api,
}) => {
  const { state, address } = shopJobs(api, { role: 'Viewer' })
  await page.goto(address)
  const handlers = page.getByRole('region', { name: 'Handlers' })
  await expect(handlers).toContainText('nightly-report')
  await expect(page.getByRole('button', { name: /^Run now/ })).toHaveCount(0)
  // A reader who cannot use the runs does not load them here.
  expect(api.requests.filter(({ path }) => path.endsWith('/invocations'))).toHaveLength(0)

  memberOf(api, alpha)
  state.app = functionApp(id, group, [live], { name: 'shop-jobs', status: 'Deleting' })
  await page.reload()
  await expect(page.getByText('This function is being deleted.')).toBeVisible()
  await expect(page.getByRole('button', { name: /^Run now/ })).toHaveCount(0)
})

test('without the permission for runs the server decides, and nothing links to them', async ({
  page,
  api,
}) => {
  const { address } = shopJobs(api)
  const access = accessFor(alpha.id, 'Member')
  const { all } = access.resourceGroups
  api.json('GET', `/api/v1/tenants/${alpha.id}/access`, {
    ...access,
    resourceGroups: {
      ...access.resourceGroups,
      all: all.filter((permission) => permission !== 'pole/functions.logs.read'),
    },
  })
  api.on('POST', command, () => ({ status: 202, body: { invocationId: 'by-hand' } }))
  await page.goto(address)
  await button(page).click()
  await confirm(page)
  await expect(page.getByText('vPole accepted the run of nightly-report.')).toBeVisible()
  await expect(page.getByRole('link', { name: 'Show the runs' })).toHaveCount(0)
  expect(api.requests.filter(({ path }) => path.endsWith('/invocations'))).toHaveLength(0)
})

test('a function that Git manages can run its timer, and one without a live release cannot', async ({
  page,
  api,
}) => {
  const { state, address } = shopJobs(api, {
    gitOps: {
      sourceId: 'source-1',
      sourceUrl: 'https://git.example.com/shop',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  await page.goto(address)
  await expect(button(page)).toBeEnabled()

  const failed = functionRelease(id, 1, [report()], {
    type: 'failed',
    failure: { code: 'readiness', message: 'No answer.', reason: null },
  })
  state.app = functionApp(id, group, [failed], { name: 'shop-jobs' })
  state.releases = [failed]
  await page.reload()
  await expect(page.getByText('It is not live, so nothing starts them now.')).toBeVisible()
  await expect(button(page)).toBeDisabled()
})

for (const theme of ['light', 'dark'] as const)
  test(`the button, the question and the reason fit the screen, ${theme}`, async ({
    page,
    api,
  }) => {
    const release = functionRelease(id, 4, [
      httpHandler('create-order'),
      report(),
      timerHandler('a-timer-with-the-longest-name-that-a-function-may-have-in-vpole', '0 * * * *'),
    ])
    const longest = `${'long'.repeat(30)}@example.com`
    const { address } = shopJobs(api, {
      release,
      runs: [startedRun('by-hand', release, report(), 0, 'Running', { ...person, email: longest })],
    })
    await useTheme(page, theme)
    await page.goto(address)
    for (const size of [mobile, desktop]) {
      await page.setViewportSize(size)
      await expect(page.getByText(/^The run that .* started/)).toBeVisible()
      await expectFitsViewport(page)
      await expectReadableText(page.getByRole('main'))
      await page.getByRole('button', { name: /^Run now: a-timer/ }).click()
      await expectReadableText(page.getByRole('dialog'))
      await page.keyboard.press('Escape')
    }
    await page.goto(`${address}/runs`)
    await page.setViewportSize(mobile)
    await expect(page.getByTestId('run-by-hand')).toContainText('Run now by')
    await expectFitsViewport(page)
  })
