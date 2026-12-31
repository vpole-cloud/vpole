// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { FunctionSpec } from '../src/modules/functions/types'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import {
  functionApp,
  functionPages,
  functionRelease,
  httpHandler,
  shopHandlers,
  timerHandler,
  type Release,
} from './support/functions'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { availableComputeProfile, placement, resourceGroup } from './support/resources'
import { ada, alpha, groupMemberOf, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const id = 'fn-shop-jobs'
const put = '/api/v1/function-apps/shop-jobs'
const settingsPage = `/functions/${id}/configuration`
const configuration = {
  environmentVariables: { LOG_LEVEL: 'info', OLD: '1' },
  secretReferences: {
    DB_PASSWORD: { secretId: 'secret-db', secret: 'orders-db', key: 'password' },
  },
}
const live = functionRelease(id, 4, Object.values(shopHandlers), undefined, { configuration })
const starting = { type: 'provisioning', startFailures: null } as const
const failed = {
  type: 'failed',
  failure: { code: 'readiness', message: 'The container answered nothing.', reason: null },
} as const

const appOf = (releases: Release[], changes: Parameters<typeof functionApp>[3] = {}) => ({
  ...functionApp(id, group, releases, { name: 'shop-jobs', ...changes }),
  tags: ['shop'],
})
const shopJobs = (
  api: FakePoleApi,
  releases: Release[] = [live],
  changes: Parameters<typeof functionApp>[3] = {},
) => {
  const { state } = functionPages(api, group, { app: appOf(releases, changes), releases })
  return {
    state,
    /**
     * What the next reads answer. The older releases stay, as on the server: the page can read the releases before the
     * function, and then it still needs the release that the function had.
     */
    now: (...next: Release[]) => {
      const older = ({ revisionNumber }: Release) =>
        next.every((release) => release.revisionNumber > revisionNumber)
      state.releases = [...next, ...state.releases.filter(older)]
      state.app = appOf(next, changes)
    },
  }
}
const accepted = (revisionNumber: number) => ({
  status: 202,
  body: {
    functionAppId: id,
    revisionId: `${id}-release-${revisionNumber}`,
    revisionNumber,
    placement: placement(id, group, { status: 'Pending' }),
  },
})
const refused = (status: number, code: string) => ({
  status,
  headers: { 'Content-Type': 'application/problem+json' },
  body: { status, title: 'Server title', code },
})

const save = (page: Page) => page.getByRole('button', { name: 'Save and roll out' })
const bar = (page: Page) => page.locator('.save-bar')
const image = (page: Page) => page.getByLabel('Container image')
const card = (page: Page, name: string) => page.locator('.function-card', { hasText: name })
const openCard = async (page: Page, name: string) => {
  await card(page, name).locator('summary').first().click()
  return page.getByRole('group', { name, exact: true })
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

for (const theme of ['light', 'dark'] as const)
  test(`the settings fit a phone and are readable, ${theme}`, async ({ page, api }) => {
    memberOf(api, alpha)
    const longest = 'a-handler-with-the-longest-name-that-a-function-may-have-in-vpole'
    shopJobs(api, [
      functionRelease(
        id,
        4,
        [
          httpHandler('create-order'),
          timerHandler('nightly-report', '0 3 * * *'),
          httpHandler(longest, { route: `${longest}/{identifier}/${longest}` }),
        ],
        undefined,
        { configuration },
      ),
    ])
    await useTheme(page, theme)
    await page.setViewportSize(mobile)
    await page.goto(settingsPage)
    await openCard(page, 'create-order')
    const report = await openCard(page, 'nightly-report')
    await report.getByText('Overlap, missed runs and retries').click()
    await report.getByLabel('Attempts', { exact: true }).fill('11')
    await openCard(page, longest)
    await page.getByRole('button', { name: 'Remove OLD' }).click()
    await page.getByText('Advanced: concurrency').click()
    await expect(page.getByLabel('Wait for a start at most, s')).toBeVisible()
    await expect(save(page)).toBeInViewport()
    await expectFitsViewport(page)
    await expectReadableText(bar(page))
    await expectReadableText(page.locator('.settings'))
  })

test('one save with the keyboard alone sends everything that the newest release has, with the changes', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { now } = shopJobs(api)
  api.on('PUT', put, ({ body }) => {
    const { spec } = body as { spec: FunctionSpec }
    now(
      functionRelease(id, 5, [shopHandlers.create], starting, {
        image: { ...live.spec.image, ...spec.image },
      }),
      live,
    )
    return accepted(5)
  })
  await page.goto(settingsPage)
  await expect(save(page)).toHaveCount(0)
  await image(page).focus()
  await page.keyboard.press('End')
  await page.keyboard.type('-beta')
  await card(page, 'nightly-report').locator('summary').first().focus()
  await page.keyboard.press('Enter')
  const report = page.getByRole('group', { name: 'nightly-report', exact: true })
  await report.getByRole('button', { name: 'Every hour' }).press('Enter')
  await expect(report).toContainText('Every hour, in UTC. Next:')
  await page.getByRole('button', { name: 'Add handler' }).press('Enter')
  // The name of the new handler has the focus.
  await page.keyboard.type('clean-up')
  await page.keyboard.press('Tab')
  await page.keyboard.press('ArrowRight')
  await page.getByRole('button', { name: 'Remove OLD' }).press('Enter')
  await page.getByRole('button', { name: 'Add variable' }).press('Enter')
  await page.keyboard.type('NOTE')
  await page.keyboard.press('Tab')
  await page.keyboard.type(' x')
  await expect(bar(page)).toContainText(
    '5 changes Image from 1.4.0 to 1.4.0-beta, handler nightly-report, new handler clean-up, variable OLD removed, new variable NOTE. Release 4 stays live until the new one is ready.',
  )
  await expect(card(page, 'nightly-report')).toContainText(
    'was Timer, 0 3 * * *, every day at 03:00 UTC',
  )
  await save(page).press('Enter')

  await expect(
    page.getByText('The changes of shop-jobs are saved. Release 5 starts now.'),
  ).toBeVisible()
  await expect(bar(page)).toHaveCount(0)
  await expect(image(page)).toHaveValue(/1\.4\.0-beta$/)
  await expect(page.locator('.function-card')).toHaveCount(1)
  const [request, ...more] = api.requestsTo('PUT', put)
  expect(more).toEqual([])
  expect(request.headers['if-match']).toBe(`"${id}.4"`)
  const { spec, ...others } = request.body as { spec: FunctionSpec }
  expect(others).toEqual({ tags: ['shop'] })
  const { server, name } = live.spec.image
  expect(spec).toMatchObject({
    image: { server, name, tag: '1.4.0-beta' },
    scaling: live.spec.scaling,
    resources: live.spec.resources,
    internetAccess: false,
  })
  expect(spec.configuration).toEqual({
    environmentVariables: { LOG_LEVEL: 'info', NOTE: ' x' },
    secretReferences: { DB_PASSWORD: { secret: 'orders-db', key: 'password' } },
  })
  expect(spec.handlers.map((handler) => handler.name)).toEqual([
    'create-order',
    'order-status',
    'sync-stock',
    'nightly-report',
    'clean-up',
  ])
  // One run at a time is usual for a timer.
  expect(spec.handlers.at(-1)).toMatchObject({
    maxConcurrencyPerInstance: 1,
    trigger: { type: 'timer' },
  })
  expect(spec.handlers[3].trigger).toMatchObject({ type: 'timer', cron: '0 * * * *' })
  expect(spec.handlers[4].trigger).toMatchObject({ type: 'timer', concurrencyPolicy: 'Forbid' })
})

test('a new compute profile is sent with its CPU and memory, and its refusal stands at the field', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  shopJobs(api)
  api.on('PUT', put, () => ({
    ...refused(422, 'function-apps.reference-unavailable'),
    body: {
      status: 422,
      title: 'Not available',
      code: 'function-apps.reference-unavailable',
      field: 'placement.computeProfile',
      name: 'medium',
    },
  }))
  await page.goto(settingsPage)
  const profile = page.getByLabel('Compute profile')
  await expect(profile.locator('option:checked')).toHaveText('Small: 100 mCPU, 128 MiB')
  await profile.selectOption({ label: 'Medium: 500 mCPU, 512 MiB' })
  await expect(bar(page)).toContainText(
    'Compute profile from Small: 100 mCPU, 128 MiB to Medium: 500 mCPU, 512 MiB',
  )
  await save(page).click()
  await expect(
    page.getByText('This choice is not available any more. Select another one.'),
  ).toBeVisible()
  expect(api.requestsTo('PUT', put)[0].body).toMatchObject({
    placement: { computeProfile: 'medium' },
    spec: { resources: { requests: { cpuMillis: 500 }, limits: { memoryMi: 512 } } },
  })
})

test('while a release starts the draft stays, the save waits, and nothing is saved by itself', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { now } = shopJobs(api)
  const next = (status: Release['status']) =>
    functionRelease(id, 5, Object.values(shopHandlers), status, {
      configuration,
      image: live.spec.image,
      scaling: { ...live.spec.scaling, maxInstances: 9 },
    })
  api.on('PUT', put, ({ headers }) => {
    if (headers['if-match'] === `"${id}.5"`) return accepted(6)
    now(next(starting), live)
    return refused(409, 'function-apps.pending-revision.exists')
  })
  await page.goto(settingsPage)
  await image(page).fill('registry.example.com/shop/jobs:2')
  await save(page).click()
  await expect(bar(page)).toContainText(
    'Release 5 is starting. You can save when it is live or has failed.',
  )
  await expect(bar(page)).toContainText('Another release started before this save')
  await expect(save(page)).toBeDisabled()
  // The fields show the release that starts, and the draft can still change.
  await expect(page.getByLabel('Max instances')).toHaveValue('9')
  await image(page).fill('registry.example.com/shop/jobs:3')

  now(next({ type: 'active', readyAtUtc: '2026-11-02T09:00:00Z' }), {
    ...live,
    status: { type: 'retired', readyAtUtc: '2026-11-01T09:00:00Z' },
  })
  await expect(save(page)).toBeEnabled()
  await expect(image(page)).toHaveValue('registry.example.com/shop/jobs:3')
  expect(api.requestsTo('PUT', put)).toHaveLength(1)
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(2)
  expect(api.requestsTo('PUT', put)[1].body).toMatchObject({
    spec: { image: { tag: '3' }, scaling: { maxInstances: 9 } },
  })
})

test('after a failed release the page says whose settings it shows, and can go back to the live ones', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  shopJobs(api, [
    functionRelease(
      id,
      5,
      [httpHandler('new-order'), ...Object.values(shopHandlers).slice(1)],
      failed,
      { configuration: { ...configuration, environmentVariables: { LOG_LEVEL: 'debug' } } },
    ),
    live,
  ])
  api.on('PUT', put, () => accepted(6))
  await page.goto(settingsPage)
  await expect(
    page.getByText(
      'Release 5 did not start. Release 4 is live. These are the settings of release 5.',
    ),
  ).toBeVisible()
  await expect(image(page)).toHaveValue(/1\.5\.0$/)
  const restore = page.getByRole('button', { name: 'Use the settings of release 4' })
  // The changes so far go away with it, also of a setting that both releases have.
  await page.getByLabel('Max instances').fill('50')
  await restore.click()
  await expect(page.getByLabel('Max instances')).toHaveValue('5')
  await expect(
    page.getByText('The form has the settings of release 4 now. Nothing is saved yet.'),
  ).toBeVisible()
  await expect(restore).toBeHidden()
  await expect(image(page)).toHaveValue(/1\.4\.0$/)
  await expect(bar(page)).toContainText(
    'Image from 1.5.0 to 1.4.0, handler new-order removed, new handler create-order, variable LOG_LEVEL, new variable OLD.',
  )
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(1)
  const { headers, body } = api.requestsTo('PUT', put)[0]
  expect(headers['if-match']).toBe(`"${id}.5"`)
  const { spec } = body as { spec: FunctionSpec }
  expect(spec.configuration.environmentVariables).toEqual({ LOG_LEVEL: 'info', OLD: '1' })
  expect(spec.handlers.map(({ name }) => name).sort()).toEqual(
    live.spec.handlers.map(({ name }) => name).sort(),
  )
})

test('Configuration says once why the release of the settings did not start', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const failure = { ...failed.failure, code: 'activation', reason: 'ErrImagePull' }
  shopJobs(api, [
    functionRelease(id, 5, Object.values(shopHandlers), { ...failed, failure }, { configuration }),
    live,
  ])
  await page.goto(settingsPage)
  await expect(page.getByText('These are the settings of release 5.')).toBeVisible()
  await expect(page.getByText('The image could not be pulled from its registry.')).toHaveCount(1)
})

test('a failed release can be tried again without a change, and a refusal says why it was not', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const broken = functionRelease(id, 5, Object.values(shopHandlers), failed, { configuration })
  const { now } = shopJobs(api, [broken, live])
  api.on('PUT', put, () => refused(409, 'function-apps.pending-revision.exists'))
  await page.goto(settingsPage)
  const again = page.getByRole('button', { name: 'Try again' })
  await image(page).fill('registry.example.com/shop/jobs:3')
  // With a change the normal save is the way.
  await expect(again).toHaveCount(0)
  await bar(page).getByRole('button', { name: 'Discard' }).click()
  await page.getByRole('button', { name: 'Discard changes' }).click()
  await expect(save(page)).toHaveCount(0)
  await again.click()
  await expect(
    page.getByText('Another release started before this attempt, so no new release started.'),
  ).toBeVisible()

  api.on('PUT', put, () => {
    now(
      functionRelease(id, 6, broken.spec.handlers, starting, {
        configuration,
        image: broken.spec.image,
      }),
      broken,
      live,
    )
    return accepted(6)
  })
  await again.press('Enter')
  await expect(
    page.getByText('Release 6 of shop-jobs starts now, with the settings of release 5.'),
  ).toBeVisible()
  await expect(again).toHaveCount(0)
  const [, { headers, body }] = api.requestsTo('PUT', put)
  expect(headers['if-match']).toBe(`"${id}.5"`)
  const { spec } = body as { spec: FunctionSpec }
  expect(spec.image).toEqual({
    server: 'registry.example.com',
    name: broken.spec.image.name,
    tag: '1.5.0',
  })
  expect(spec.scaling).toEqual(broken.spec.scaling)
  expect(spec.handlers.map(({ name }) => name)).toEqual(broken.spec.handlers.map((h) => h.name))
  expect(body).not.toHaveProperty('placement')
})

test('only somebody who may change the function can try a failed release again', async ({
  page,
  api,
}) => {
  groupMemberOf(api, alpha, { [group.id]: 'Viewer' })
  shopJobs(api, [
    functionRelease(id, 5, Object.values(shopHandlers), failed, { configuration }),
    live,
  ])
  await page.goto(settingsPage)
  await expect(page.getByText('Release 5 did not start. Release 4 is live.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Try again' })).toHaveCount(0)
})

test('a save of equal values keeps the release, and the form can still save another change', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  shopJobs(api)
  api.on('PUT', put, ({ body }) =>
    accepted((body as { spec: FunctionSpec }).spec.scaling.maxInstances === 5 ? 4 : 5),
  )
  await page.goto(settingsPage)
  const most = page.getByLabel('Max instances')
  await most.fill('05')
  await save(page).click()
  await expect(
    page.getByText(
      'These are the settings that shop-jobs has already. Release 4 stays, and no new one starts.',
    ),
  ).toBeVisible()
  await expect(most).toHaveValue('5')
  await expect(save(page)).toHaveCount(0)
  await most.fill('9')
  await save(page).click()
  await expect(
    page.getByText('The changes of shop-jobs are saved. Release 5 starts now.'),
  ).toBeVisible()
  expect(api.requestsTo('PUT', put)).toHaveLength(2)
})

test('the settings of the live release come with a profile, because the server would keep the new one', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const large = {
    requests: { cpuMillis: 2000, memoryMi: 4096 },
    limits: { cpuMillis: 4000, memoryMi: 8192 },
  }
  shopJobs(api, [
    functionRelease(id, 5, Object.values(shopHandlers), failed, { resources: large }),
    live,
  ])
  const { requests, limits } = live.spec.resources
  const profile = (technicalName: string) => ({
    ...availableComputeProfile,
    id: technicalName,
    technicalName,
    displayName: technicalName,
    isDefault: false,
    resources: { requests, limits },
  })
  const profiles = [profile('batch'), profile('web')]
  api.on('GET', '/api/v1/compute-profiles/available', () => ({ body: profiles }))
  api.on('PUT', put, () => accepted(6))
  await page.goto(settingsPage)
  await page.getByRole('button', { name: 'Use the settings of release 4' }).click()
  // Two profiles have these numbers, and nothing says which one it was.
  await expect(page.getByText('Select a profile. A release records only')).toBeVisible()
  await save(page).click()
  await expect(page.getByLabel('Compute profile')).toBeFocused()
  expect(api.requestsTo('PUT', put)).toHaveLength(0)

  await expect(page.getByLabel('Compute profile').locator('option:checked')).toHaveText(
    '100 mCPU, 128 MiB',
  )
  await page.getByLabel('Compute profile').selectOption({ label: 'web: 100 mCPU, 128 MiB' })
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(1)
  expect(api.requestsTo('PUT', put)[0].body).toMatchObject({
    placement: { computeProfile: 'web' },
    spec: { resources: { requests, limits } },
  })
})

test('CPU and memory that no profile has are shown, and a save of something else keeps them', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const own = {
    requests: { cpuMillis: 150, memoryMi: 300 },
    limits: { cpuMillis: 700, memoryMi: 900 },
  }
  const compute = { profile: { computeProfileId: 'small' }, displayName: 'Small', ...own }
  shopJobs(api, [
    functionRelease(id, 4, Object.values(shopHandlers), undefined, { resources: own }),
  ])
  api.on('GET', '/api/v1/resource-deployments', () => ({
    body: [placement(id, group, { compute: { ...compute, extendedResources: [] } })],
  }))
  api.on('PUT', put, () => accepted(5))
  await page.goto(settingsPage)
  await expect(page.getByLabel('Compute profile').locator('option:checked')).toHaveText(
    '150 mCPU, 300 MiB',
  )
  await page.getByLabel('Max instances').fill('9')
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(1)
  const { body } = api.requestsTo('PUT', put)[0]
  expect(body).toMatchObject({ spec: { resources: own, scaling: { maxInstances: 9 } } })
  expect(body).not.toHaveProperty('placement')
})

test('a change by somebody else is taken over, and only the same handler asks', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { now } = shopJobs(api)
  const { create, status, stock } = shopHandlers
  const readyAtUtc = '2026-11-02T09:00:00Z'
  const releases = (number: number, cron: string) =>
    now(
      functionRelease(
        id,
        number,
        [create, status, stock, timerHandler('nightly-report', cron)],
        { type: 'active', readyAtUtc },
        { configuration, image: live.spec.image, internetAccess: true },
      ),
    )
  api.on('PUT', put, ({ headers }) => {
    if (headers['if-match'] === `"${id}.4"`) releases(5, '0 3 * * *')
    else if (headers['if-match'] === `"${id}.5"`) releases(6, '0 5 * * *')
    else return accepted(7)
    return refused(412, 'function-apps.version-changed')
  })
  await page.goto(settingsPage)
  const report = await openCard(page, 'nightly-report')
  await report.getByLabel('Cron, UTC').fill('0 4 * * *')
  await save(page).click()
  await expect(bar(page)).toContainText('Somebody else changed the function, so nothing was saved.')
  await expect(page.getByLabel('Internet access')).toBeChecked()
  await expect(page.locator('.setting-conflict')).toHaveCount(0)

  await save(page).click()
  const question = card(page, 'nightly-report').getByRole('alert')
  await expect(question).toContainText('Timer, 0 5 * * *, every day at 05:00 UTC')
  await expect(bar(page)).toContainText('Choose a value at each of them.')
  await save(page).click()
  await expect(question.getByRole('button', { name: 'Use the new value' })).toBeFocused()
  expect(api.requestsTo('PUT', put)).toHaveLength(2)
  await question.getByRole('button', { name: 'Keep mine' }).click()
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(3)
  const { spec } = api.requestsTo('PUT', put)[2].body as { spec: FunctionSpec }
  expect(spec.handlers[3].trigger).toMatchObject({ cron: '0 4 * * *' })
  expect(spec.internetAccess).toBe(true)
})

test('a change of the rules of a timer alone is named in the question', async ({ page, api }) => {
  memberOf(api, alpha)
  const { now } = shopJobs(api)
  const { create, status, stock } = shopHandlers
  const report = live.spec.handlers.find(({ name }) => name === 'nightly-report')!
  if (report.trigger.type !== 'timer') throw new Error('The report is a timer')
  const { trigger } = report
  api.on('PUT', put, () => {
    const retry = { ...trigger.retry, maxAttempts: 7 }
    now(
      functionRelease(
        id,
        5,
        [create, status, stock, { ...report, trigger: { ...trigger, retry } }],
        undefined,
        { configuration, image: live.spec.image },
      ),
    )
    return refused(412, 'function-apps.version-changed')
  })
  // The releases can arrive before the function that they belong to. The typed value stays then too.
  let late = false
  await page.route(/\/function-apps\/fn-shop-jobs$/, async (route) => {
    if (late) await new Promise((resolve) => setTimeout(resolve, 500))
    await route.fallback()
  })
  await page.goto(settingsPage)
  const card5 = await openCard(page, 'nightly-report')
  await card5.getByLabel('Cron, UTC').fill('0 4 * * *')
  late = true
  await save(page).click()
  await expect(card(page, 'nightly-report').getByRole('alert')).toContainText('7 attempts')
})

test('what is typed into the rules of a timer stays, key by key', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api)
  api.on('PUT', put, () => accepted(5))
  await page.goto(settingsPage)
  const report = await openCard(page, 'nightly-report')
  await report.getByText('Overlap, missed runs and retries').click()
  const waits = report.getByLabel('Wait between attempts, s')
  const before = await waits.inputValue()
  await waits.press('End')
  await page.keyboard.type(', 120')
  await expect(waits).toHaveValue(`${before}, 120`)

  const attempts = report.getByLabel('Attempts', { exact: true })
  await attempts.fill('')
  await report.getByText('Overlap, missed runs and retries').click()
  await expect(attempts).toBeHidden()
  await save(page).click()
  await expect(attempts).toBeFocused()
  await page.keyboard.type('10')
  await expect(attempts).toHaveValue('10')
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(1)
  const { spec } = api.requestsTo('PUT', put)[0].body as { spec: FunctionSpec }
  expect(spec.handlers.find(({ name }) => name === 'nightly-report')!.trigger).toMatchObject({
    retry: { maxAttempts: 10, backoffSeconds: [...before.split(',').map(Number), 120] },
  })
})

test('a save that is refused behind another section says so after the return', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  shopJobs(api)
  let answer = () => {}
  const answered = new Promise<void>((resolve) => (answer = resolve))
  api.on('PUT', put, async () => {
    await answered
    return refused(409, 'function-apps.secret-reference-unavailable')
  })
  await page.goto(settingsPage)
  await page.getByLabel('Max instances').fill('6')
  await save(page).click()
  const sections = page.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Runs' }).click()
  await sections.getByRole('link', { name: 'Configuration' }).click()
  await expect(page.getByRole('button', { name: 'Saving…' })).toBeDisabled()
  await expect(page.getByLabel('Max instances')).toBeDisabled()
  await sections.getByRole('link', { name: 'Runs' }).click()
  answer()
  await expect(sections.getByRole('link', { name: 'Configuration' })).toContainText(
    'unsaved changes',
  )
  await sections.getByRole('link', { name: 'Configuration' }).click()
  await expect(bar(page)).toContainText('The function has no access to a secret')
  await expect(page.getByLabel('Max instances')).toHaveValue('6')
  await expect(save(page)).toBeEnabled()
})

test('a second save after a lost answer cannot take effect twice', async ({ page, api }) => {
  memberOf(api, alpha)
  const { now } = shopJobs(api)
  await page.goto(settingsPage)
  await page.getByLabel('Max instances').fill('6')
  await page.route(`**${put}`, (route) => route.abort(), { times: 1 })
  await save(page).click()
  await expect(bar(page)).toContainText('the changes may be saved already')
  api.on('PUT', put, () => {
    // The first save arrived after all.
    now(
      functionRelease(id, 5, live.spec.handlers, starting, {
        configuration,
        image: live.spec.image,
        scaling: { ...live.spec.scaling, maxInstances: 6 },
      }),
      live,
    )
    return refused(412, 'function-apps.version-changed')
  })
  await save(page).click()
  await expect(bar(page)).toHaveCount(0)
  await expect(page.getByLabel('Max instances')).toHaveValue('6')
  expect(api.requestsTo('PUT', put).map(({ headers }) => headers['if-match'])).toEqual([
    `"${id}.4"`,
  ])
})

test('when Git takes the function over, the draft goes away and nothing asks about it', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const next = functionRelease(id, 5, live.spec.handlers, starting, { configuration })
  // The page reads often while a release starts.
  const { state } = shopJobs(api, [next, live])
  await page.goto(settingsPage)
  await page.getByLabel('Max instances').fill('6')
  await expect(bar(page)).toBeVisible()
  state.app = appOf([next, live], {
    gitOps: {
      sourceId: 'source-1',
      sourceUrl: 'https://git.example.com/shop',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  await expect(page.getByText('Git manages this configuration')).toBeVisible()
  await expect(bar(page)).toHaveCount(0)
  await expect(page.locator('.settings').locator('input, select, button')).toHaveCount(0)
  await page.getByTestId('section-links').getByRole('link', { name: 'Runs' }).click()
  await page.getByRole('main').getByRole('link', { name: 'Functions' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(page).toHaveURL(/\/functions$/)
})

test('a variable whose secret is gone must be removed before a save', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api, [
    functionRelease(id, 4, [shopHandlers.create], undefined, {
      configuration: {
        environmentVariables: {},
        secretReferences: { TOKEN: { secretId: 'gone', secret: null, key: 'token' } },
      },
    }),
  ])
  api.on('PUT', put, () => accepted(5))
  await page.goto(settingsPage)
  await expect(page.getByText('This secret no longer exists. Remove the variable')).toBeVisible()
  await page.getByLabel('Max instances').fill('6')
  await save(page).click()
  const remove = page.getByRole('button', { name: 'Remove TOKEN' })
  await expect(remove).toBeFocused()
  expect(api.requestsTo('PUT', put)).toEqual([])
  await remove.click()
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(1)
  expect(api.requestsTo('PUT', put)[0].body).toMatchObject({
    spec: { configuration: { secretReferences: {} } },
  })
})

test('a problem inside a closed part opens it and gets the focus', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api)
  await page.goto(settingsPage)
  const advanced = page.getByText('Advanced: concurrency')
  await advanced.click()
  // Every HTTP handler of the function may take eight calls.
  await page.getByLabel('Most calls at the same time').fill('7')
  await advanced.click()
  await save(page).click()
  const first = page.getByRole('group', { name: 'create-order', exact: true })
  await expect(first.getByLabel('Calls at the same time')).toBeFocused()
  await expect(first).toContainText('Use at most 7, the limit of the whole function.')
  await page.getByRole('button', { name: 'Add handler' }).click()
  const added = page.getByRole('group', { name: 'New handler' })
  await added.getByLabel('Route').fill('orders')
  await expect(added).toContainText('create-order already answers POST on this route.')
  await expect(added).toContainText('Give the handler a name.')
  expect(api.requestsTo('PUT', put)).toEqual([])
})

test('a draft survives another section, and Reload and Back ask first', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api)
  await page.goto('/functions')
  await page.getByRole('link', { name: 'shop-jobs' }).click()
  const sections = page.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Configuration' }).click()
  await page.getByLabel('Max instances').fill('6')
  await expect(sections.getByRole('link', { name: 'Configuration' })).toContainText(
    'unsaved changes',
  )
  await sections.getByRole('link', { name: 'Runs' }).click()
  await expect(bar(page)).toBeHidden()
  await page.goBack()
  await expect(page.getByLabel('Max instances')).toHaveValue('6')

  const asked: string[] = []
  page.on('dialog', (dialog) => {
    asked.push(dialog.type())
    void dialog.accept()
  })
  await page.reload()
  expect(asked).toEqual(['beforeunload'])
  await expect(page.getByLabel('Max instances')).toHaveValue('5')
})

test('the number of instances that are always ready can be typed over a zero', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  shopJobs(api)
  api.on('PUT', put, () => accepted(5))
  await page.goto(settingsPage)
  await page.getByLabel('Max instances').fill('30')
  await page.getByLabel('Without calls').selectOption('Always ready')
  const ready = page.getByLabel('Instances always ready')
  await ready.fill('10')
  await ready.press('Home')
  await page.keyboard.press('Delete')
  await expect(ready).toHaveValue('0')
  await save(page).click()
  await expect(ready).toBeFocused()
  await expect(page.getByText('Use a whole number from 1.')).toBeVisible()
  expect(api.requestsTo('PUT', put)).toEqual([])
  await page.keyboard.press('Home')
  await page.keyboard.type('2')
  await expect(ready).toHaveValue('20')
  await save(page).click()
  await expect.poll(() => api.requestsTo('PUT', put).length).toBe(1)
  expect(api.requestsTo('PUT', put)[0].body).toMatchObject({
    spec: { scaling: { minInstances: 20, maxInstances: 30 } },
  })
})

test('a typed zero ends when somebody else saves that number, or when the reader takes theirs', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  // The page reads a function often while a release starts.
  const saved = (number: number, minInstances: number) =>
    functionRelease(id, number, live.spec.handlers, starting, {
      configuration,
      scaling: { ...live.spec.scaling, minInstances },
    })
  const { now } = shopJobs(api, [saved(4, 1)])
  await page.goto(settingsPage)
  const ready = page.getByLabel('Instances always ready')
  const choice = page.getByLabel('Without calls')
  await ready.fill('0')
  now(saved(5, 0))
  await expect(choice).toHaveValue('zero')
  await expect(page.getByText('Use a whole number from 1.')).toHaveCount(0)
  await expect(bar(page)).toHaveCount(0)

  now(saved(6, 1))
  await expect(ready).toHaveValue('1')
  await ready.fill('0')
  now(saved(7, 3))
  // The field stays while the reader has not answered.
  await page.getByRole('button', { name: 'Use the new value' }).click()
  await expect(ready).toHaveValue('3')
  now(saved(8, 0))
  await expect(choice).toHaveValue('zero')
  await expect(ready).toHaveCount(0)
})

test('discarding asks first and names what is lost', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api)
  await page.goto(settingsPage)
  await page.getByLabel('Without calls').selectOption('Always ready')
  await page.getByLabel('Instances always ready').fill('2')
  await bar(page).getByRole('button', { name: 'Discard' }).click()
  const question = page.getByRole('dialog', { name: 'Discard the changes?' })
  await expect(question).toContainText('Instances always ready from 0 to 2')
  await question.getByRole('button', { name: 'Discard changes' }).click()
  await expect(page.getByLabel('Without calls')).toHaveValue('zero')
  await expect(bar(page)).toHaveCount(0)
})

test('without the permission to change, and for Git, the settings are text', async ({
  page,
  api,
}) => {
  const settings = page.locator('.settings')
  const isText = async () => {
    for (const text of ['1.4.0', 'nightly-report', '3 attempts', 'LOG_LEVEL', 'DB_PASSWORD'])
      await expect(settings).toContainText(text)
    await expect(settings.locator('input, select, textarea, button')).toHaveCount(0)
  }
  groupMemberOf(api, alpha, { [group.id]: 'Viewer' })
  shopJobs(api)
  await page.goto(settingsPage)
  await expect(page.getByText('Your access does not allow changing these settings.')).toBeVisible()
  await isText()

  memberOf(api, alpha)
  shopJobs(api, [live], {
    gitOps: {
      sourceId: 'source-1',
      sourceUrl: 'https://git.example.com/shop',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  await page.reload()
  await expect(page.getByText('Git manages this configuration')).toBeVisible()
  await isText()
})

test('a function without a release has no settings', async ({ page, api }) => {
  memberOf(api, alpha)
  shopJobs(api, [])
  await page.goto(settingsPage)
  await expect(page.getByText('This function has no release yet')).toBeVisible()
})
