// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { functionApp, functionPages, functionRelease, timerHandler } from './support/functions'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableComputeProfile,
  defaultIsolationScope,
  placement,
  resourceGroup,
} from './support/resources'
import { ada, alpha, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const post = '/api/v1/function-apps'
const id = 'fn-reports'
const failed = {
  type: 'failed',
  failure: { code: 'readiness', message: 'The container answered nothing.', reason: null },
} as const

/** A tenant with one group. The function of the reads exists once the server created it. */
const world = (
  api: FakePoleApi,
  status: Parameters<typeof functionRelease>[3] = { type: 'provisioning', startFailures: null },
) => {
  memberOf(api, alpha)
  const releases = [functionRelease(id, 1, [timerHandler('report', '0 3 * * *')], status)]
  functionPages(api, group, {
    app: functionApp(id, group, releases, { name: 'reports' }),
    releases,
  })
  api.json('GET', `/api/v1/resource-groups/${group.id}/isolation-scopes`, [
    defaultIsolationScope(group),
  ])
}
const created = () => ({
  status: 202,
  body: {
    functionAppId: id,
    revisionId: `${id}-release-1`,
    revisionNumber: 1,
    placement: placement(id, group, { status: 'Pending' }),
  },
})
const refused = (status: number, code: string, problem = {}) => ({
  status,
  headers: { 'Content-Type': 'application/problem+json' },
  body: { status, title: 'The server refused it.', code, ...problem },
})

const create = (page: Page) => page.getByRole('button', { name: 'Create function' })
const nameField = (page: Page) => page.getByLabel('Name', { exact: true })
const route = (page: Page) => page.getByLabel('Route prefix')
const image = (page: Page) => page.getByLabel('Container image')
const summary = (page: Page) => page.getByRole('region', { name: 'What will be created' })
const more = (page: Page) => page.locator('summary', { hasText: 'More settings' })

/** Everything that a function with one timer needs. */
const fill = async (page: Page) => {
  await page.goto('/functions/new')
  await image(page).fill('ghcr.io/shop/reports:1.0.0')
  await nameField(page).fill('reports')
  await page.getByLabel('Handler name').fill('report')
  await page.getByRole('radio', { name: 'Timer' }).check()
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('a function is created with the keyboard alone, and its page opens in place of the form', async ({
  page,
  api,
}) => {
  world(api)
  api.on('POST', post, created)
  await page.goto('/functions')
  await page.getByRole('link', { name: 'New function' }).press('Enter')
  await image(page).focus()
  await page.keyboard.type('ghcr.io/shop/reports:1.0.0')
  await page.keyboard.press('Tab')
  await page.keyboard.type('reports')
  // The route follows the name.
  await expect(route(page)).toHaveValue('reports')
  await page.getByLabel('Handler name').focus()
  await page.keyboard.type('report')
  await page.keyboard.press('Tab')
  await page.keyboard.press('ArrowRight')
  await expect(page.getByLabel('Cron, UTC')).toHaveValue('0 3 * * *')
  await expect(summary(page)).toContainText('reports in Applications')
  await expect(summary(page)).toContainText('1 timer handler')
  await expect(summary(page)).toContainText('every day at 03:00 UTC')
  await expect(summary(page)).toContainText('0 to 5, each with 100 mCPU and 128 MiB of memory')
  await create(page).press('Enter')

  await expect(page).toHaveURL(`/functions/${id}`)
  await expect(page.getByText('reports is created. Its first release starts now.')).toBeVisible()
  const [request, ...others] = api.requestsTo('POST', post)
  expect(others).toEqual([])
  const { requests, limits } = availableComputeProfile.resources
  expect(request.body).toEqual({
    name: 'reports',
    functionRoute: 'reports',
    resourceGroup: 'Applications',
    tags: [],
    placement: {
      isolationScope: defaultIsolationScope(group).name,
      computeProfile: availableComputeProfile.technicalName,
    },
    spec: {
      image: { server: 'ghcr.io', name: 'shop/reports', tag: '1.0.0' },
      configuration: { environmentVariables: {}, secretReferences: {} },
      resources: { requests, limits },
      scaling: {
        minInstances: 0,
        maxInstances: 5,
        targetConcurrencyPerInstance: 8,
        maxConcurrencyPerInstance: 10,
        scaleDownDelaySeconds: 60,
        activationTimeoutSeconds: 60,
      },
      handlers: [
        {
          name: 'report',
          maxConcurrencyPerInstance: 1,
          trigger: {
            type: 'timer',
            cron: '0 3 * * *',
            concurrencyPolicy: 'Forbid',
            misfirePolicy: 'FireOnce',
            retry: { maxAttempts: 3, backoffSeconds: [30, 60] },
          },
        },
      ],
      internetAccess: false,
    },
  })
  await page.goBack()
  await expect(page).toHaveURL('/functions')
})

test('everything under "More settings" is sent, and its closed panel says what is in it', async ({
  page,
  api,
}) => {
  world(api)
  api.on('POST', post, created)
  await fill(page)
  await expect(more(page)).toContainText(
    '10 concurrent calls per instance, scales down after 1 minute, no internet access.',
  )
  await page.getByRole('radio', { name: 'Always ready' }).check()
  await page.getByLabel('Instances always ready').fill('2')
  await more(page).click()
  await page.getByLabel('Most calls at the same time').fill('20')
  await page.getByLabel('Stop idle instances after, s').fill('300')
  await page.getByLabel('Tags').fill('shop, nightly')
  await page.getByLabel('The code may call addresses on the internet').check()
  await page.getByRole('button', { name: 'Add variable' }).click()
  await page.getByLabel('Name of the new variable').fill('LANGUAGE')
  await page.getByLabel('Value of LANGUAGE').fill('uk')
  await more(page).click()
  await expect(more(page)).toContainText(
    '20 concurrent calls per instance, scales down after 5 minutes, internet access, 1 variable.',
  )
  await expect(summary(page)).toContainText('2 to 5')
  await create(page).click()
  await expect(page).toHaveURL(`/functions/${id}`)
  expect(api.requestsTo('POST', post)[0].body).toMatchObject({
    tags: ['shop', 'nightly'],
    spec: {
      configuration: { environmentVariables: { LANGUAGE: 'uk' } },
      scaling: { minInstances: 2, maxConcurrencyPerInstance: 20, scaleDownDelaySeconds: 300 },
      internetAccess: true,
    },
  })
})

test('nothing is sent while something is missing, and the first such field gets the focus', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto('/functions/new')
  await expect(create(page)).toBeEnabled()
  await expect(page.locator('.field-error')).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Handlers' })).toContainText('see More settings')
  await create(page).click()
  await expect(image(page)).toBeFocused()
  await expect(page.getByText('Give the function an image.')).toBeVisible()
  await expect(page.getByText('Give the function a name.')).toBeVisible()
  // The route is empty only because the name is.
  await expect(page.getByText('Give the function a route.')).toHaveCount(0)

  await image(page).fill('ghcr.io/shop/reports:1.0.0')
  await nameField(page).fill('reports')
  // A closed card opens for its problem.
  await page.locator('.function-card summary').first().click()
  await create(page).click()
  await expect(page.getByLabel('Handler name')).toBeFocused()

  await page.getByRole('button', { name: 'Remove handler' }).click()
  await expect(summary(page)).toContainText('No handlers yet')
  await create(page).click()
  await expect(page.getByText('A function needs at least one handler.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Add handler' })).toBeFocused()
  expect(api.requestsTo('POST', post)).toHaveLength(0)
})

test('a problem under "More settings" opens it', async ({ page, api }) => {
  world(api)
  await fill(page)
  await more(page).click()
  await page.getByLabel('Wait for a start at most, s').fill('121')
  await more(page).click()
  await create(page).click()
  await expect(page.getByLabel('Wait for a start at most, s')).toBeFocused()
  await expect(page.getByText('Use a whole number from 1 to 120.')).toBeVisible()
  expect(api.requestsTo('POST', post)).toHaveLength(0)
})

test('a route of its own no longer follows the name, and vPole keeps some routes', async ({
  page,
  api,
}) => {
  world(api)
  await fill(page)
  await route(page).fill('api')
  await expect(page.getByText('vPole uses this route itself. Use another one.')).toBeVisible()
  await create(page).click()
  await expect(route(page)).toBeFocused()
  await route(page).fill('shop')
  await nameField(page).fill('nightly-reports')
  await expect(route(page)).toHaveValue('shop')
  await page.getByRole('radio', { name: 'HTTP' }).check()
  await expect(page.getByRole('region', { name: 'Handlers' })).toContainText('/functions/shop/')
  expect(api.requestsTo('POST', post)).toHaveLength(0)
})

test('a taken name or route is said at its field, and another one can be sent', async ({
  page,
  api,
}) => {
  world(api)
  const answers = [
    refused(409, 'function-apps.name-already-exists', { name: 'reports' }),
    refused(409, 'function-apps.route-already-exists', { functionRoute: 'reports' }),
    created(),
  ]
  api.on('POST', post, () => answers.shift()!)
  await fill(page)
  await create(page).click()
  await expect(nameField(page)).toHaveAttribute('aria-invalid', 'true')
  await expect(page.getByText('Another function of this tenant has this name.')).toHaveCount(2)
  await expect(route(page)).toHaveAttribute('aria-invalid', 'false')
  await create(page).click()
  await expect(route(page)).toHaveAttribute('aria-invalid', 'true')
  await expect(nameField(page)).toHaveAttribute('aria-invalid', 'false')
  // The refusal is about the route that was sent.
  await route(page).fill('shop-reports')
  await expect(route(page)).toHaveAttribute('aria-invalid', 'false')
  await create(page).click()
  await expect(page).toHaveURL(`/functions/${id}`)
  expect(api.requestsTo('POST', post)[2].body).toMatchObject({
    name: 'reports',
    functionRoute: 'shop-reports',
  })
})

test('a quota and a choice that is gone are said at their fields', async ({ page, api }) => {
  world(api)
  const answers = [
    refused(422, 'quotas.reservation.exceeded', {
      quota: 'WorkloadInstances',
      requested: 5,
      limit: 3,
    }),
    refused(422, 'function-apps.reference-unavailable', {
      field: 'placement.isolationScope',
      name: 'default',
    }),
    refused(400, 'validation', {
      errors: { ResourceGroup: ['This group is gone.'], Tags: ['A tag is too long.'] },
    }),
    refused(422, 'quotas.reservation.exceeded', {
      quota: 'FunctionAppCount',
      requested: 1,
      limit: 2,
    }),
  ]
  api.on('POST', post, () => answers.shift()!)
  await fill(page)
  await create(page).click()
  await expect(page.getByLabel('Max instances')).toHaveAttribute('aria-invalid', 'true')
  await expect(summary(page)).toContainText('The tenant quota for instances is 3')
  await page.getByLabel('Max instances').fill('2')
  await expect(page.getByLabel('Max instances')).toHaveAttribute('aria-invalid', 'false')
  await create(page).click()
  await expect(page.getByLabel('Isolation scope')).toHaveAttribute('aria-invalid', 'true')
  await create(page).click()
  await expect(page.getByLabel('Resource group')).toHaveAttribute('aria-invalid', 'true')
  await expect(page.getByLabel('Tags')).toHaveAttribute('aria-invalid', 'true')
  await create(page).click()
  await expect(summary(page)).toContainText('The tenant quota for functions is 2 functions')
})

test('two presses create one function, and a lost answer does not say that nothing happened', async ({
  page,
  api,
}) => {
  world(api)
  let answer = () => {}
  const held = new Promise<void>((resolve) => (answer = resolve))
  api.on('POST', post, async () => {
    await held
    return { status: 504, headers: { 'Content-Type': 'text/html' }, body: '' }
  })
  await fill(page)
  await create(page).dblclick()
  await expect(page.getByRole('button', { name: 'Creating…' })).toBeDisabled()
  answer()
  await expect(summary(page)).toContainText(
    'vPole did not answer, so the function may exist already.',
  )
  await expect(nameField(page)).toHaveValue('reports')
  expect(api.requestsTo('POST', post)).toHaveLength(1)
  // The function exists after all: its name keeps a second one away.
  api.on('POST', post, () => refused(409, 'function-apps.name-already-exists'))
  await create(page).click()
  await expect(nameField(page)).toHaveAttribute('aria-invalid', 'true')
})

test('an open form asks before it is lost', async ({ page, api }) => {
  world(api)
  await page.goto('/functions/new')
  await page.getByRole('link', { name: 'Cancel' }).click()
  await expect(page).toHaveURL('/functions')
  await page.getByRole('link', { name: 'New function' }).click()
  await page.locator('.function-card summary').first().waitFor()
  await page.getByLabel('Handler name').fill('report')
  await page.getByRole('link', { name: 'Cancel' }).click()
  const question = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
  await expect(question).toContainText('Your changes in New function will be lost.')
  await question.getByRole('button', { name: 'Discard and continue' }).click()
  await expect(page).toHaveURL('/functions')
})

test('what is typed stays, also a zero on the way to another number', async ({ page, api }) => {
  world(api)
  api.on('POST', post, created)
  await page.goto('/functions/new')
  await nameField(page).pressSequentially('re')
  // A short name is still being typed, so the route that follows it says nothing.
  await expect(route(page)).toHaveAttribute('aria-invalid', 'false')
  await fill(page)
  await page.getByLabel('Max instances').fill('30')
  await page.getByRole('radio', { name: 'Always ready' }).check()
  const ready = page.getByLabel('Instances always ready')
  await ready.fill('10')
  await ready.press('Home')
  await page.keyboard.press('Delete')
  await expect(ready).toHaveAttribute('aria-invalid', 'true')
  await create(page).click()
  await expect(ready).toBeFocused()
  await page.keyboard.press('Home')
  await page.keyboard.type('2')
  await expect(ready).toHaveValue('20')
  await create(page).click()
  await expect(page).toHaveURL(`/functions/${id}`)
  expect(api.requestsTo('POST', post).map(({ body }) => body)).toMatchObject([
    { spec: { scaling: { minInstances: 20, maxInstances: 30 } } },
  ])
})

test('changes that were taken back are not asked about', async ({ page, api }) => {
  world(api)
  await page.goto('/functions/new')
  await image(page).fill('x')
  await image(page).fill('')
  await page.getByRole('radio', { name: 'Always ready' }).check()
  await page.getByRole('radio', { name: 'Scale to zero' }).check()
  await page.getByRole('radio', { name: 'Timer' }).check()
  await page.getByRole('radio', { name: 'HTTP' }).check()
  await page.getByRole('link', { name: 'Cancel' }).click()
  await expect(page).toHaveURL('/functions')
  await expect(page.getByRole('dialog')).toHaveCount(0)
})

test('when the first release does not start, its notice leads to the settings', async ({
  page,
  api,
}) => {
  world(api, failed)
  await page.goto(`/functions/${id}`)
  const notice = page.getByText('Release 1 did not start. No release is live.')
  await expect(notice).toBeVisible()
  await page.getByRole('link', { name: 'Change the settings' }).click()
  await expect(page).toHaveURL(`/functions/${id}/configuration`)
  await expect(page.getByRole('link', { name: 'Change the settings' })).toHaveCount(0)
})

for (const theme of ['light', 'dark'] as const)
  test(`the form is readable and fits a phone in the ${theme} theme`, async ({ page, api }) => {
    world(api)
    await useTheme(page, theme)
    await page.setViewportSize(mobile)
    await page.goto('/functions/new')
    const long = 'a'.repeat(30)
    await image(page).fill(`registry.example.com/${'team/'.repeat(12)}jobs:1.0.0`)
    await nameField(page).fill(long)
    await route(page).fill('r'.repeat(63))
    await page.getByLabel('Handler name').fill('h'.repeat(63))
    await page.getByLabel('Route', { exact: true }).fill(`${'orders/'.repeat(12)}{id}`)
    await page.getByRole('radio', { name: 'Always ready' }).check()
    await more(page).click()
    await page.getByRole('button', { name: 'Add variable' }).click()
    await create(page).click()
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })
