// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import {
  functionApp,
  functionPages,
  functionRelease,
  shopHandlers,
  type Release,
} from './support/functions'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { placement, resourceGroup } from './support/resources'
import { ada, alpha, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const id = 'fn-shop-jobs'
const command = '/api/v1/function-apps/shop-jobs/redeploy'
const releasesOf = `/api/v1/function-apps/${id}/revisions`
const starting = { type: 'provisioning', startFailures: null } as const
const failed = {
  type: 'failed',
  failure: { code: 'readiness', message: 'The container answered nothing.' },
} as const
const release = (number: number, status?: Release['status']) =>
  functionRelease(id, number, Object.values(shopHandlers), status, { image: { tag: '1.4.0' } })
const replaced = {
  type: 'draining',
  readyAtUtc: '2026-11-01T10:00:00Z',
  drainingSinceUtc: null,
} as const
const live = release(4)

const shopJobs = (api: FakePoleApi, ...releases: Release[]) => {
  memberOf(api, alpha)
  const appOf = (items: Release[]) => functionApp(id, group, items, { name: 'shop-jobs' })
  const { state, address } = functionPages(api, group, { app: appOf(releases), releases })
  /** What the next reads answer. */
  const now = (...next: Release[]) => {
    state.releases = next
    state.app = appOf(next)
  }
  return { address, now }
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
const question = (page: Page) => page.getByRole('dialog', { name: 'Deploy shop-jobs again?' })
const confirm = (page: Page) =>
  question(page).getByRole('button', { name: 'Deploy again', exact: true })
const ask = async (page: Page) => {
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Deploy again' }).click()
  await expect(question(page)).toBeVisible()
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('the newest settings run again as a new release, by keyboard', async ({ page, api }) => {
  const { address, now } = shopJobs(api, live)
  api.on('POST', command, () => {
    now(release(5, starting), live)
    return accepted(5)
  })
  await page.goto(`${address}/deployments`)
  const actions = page.getByRole('button', { name: 'More actions' })
  await actions.press('Enter')
  await page.getByRole('menuitem', { name: 'Deploy again' }).press('Enter')
  await expect(question(page)).toContainText(
    'This starts a new release with the settings of release 4. Release 4 stays live until the new one is ready.',
  )
  await expect(question(page)).toContainText('failed runs of the releases before it')
  await expect(question(page)).not.toContainText('Git')
  await expect(question(page).getByRole('button', { name: 'Cancel' })).toBeFocused()
  await page.keyboard.press('Tab')
  await page.keyboard.press('Enter')
  await expect(
    page.getByText('Release 5 of shop-jobs starts now, with the settings of release 4.'),
  ).toBeVisible()
  await expect(question(page)).toHaveCount(0)
  await expect(actions).toBeFocused()
  await expect(page.getByTestId('release-5')).toContainText('The same configuration again')
  const [{ headers, body }] = api.requestsTo('POST', command)
  expect(headers['if-match']).toBe(`"${id}.4"`)
  expect(body ?? null).toBeNull()
})

test('a failed release is tried again while an older one stays live', async ({ page, api }) => {
  const web = (number: number, status?: Release['status']) =>
    functionRelease(id, number, [shopHandlers.create], status)
  const { address } = shopJobs(api, web(5, failed), web(4))
  api.on('POST', command, () => accepted(6))
  await page.goto(address)
  await ask(page)
  await expect(question(page)).toContainText(
    'with the settings of release 5. Release 4 stays live until the new one is ready.',
  )
  // The live release has no timer, so it has no runs.
  await expect(question(page)).not.toContainText('retried')
  await confirm(page).click()
  await expect(
    page.getByText('Release 6 of shop-jobs starts now, with the settings of release 5.'),
  ).toBeVisible()
})

test('failed runs count when only the live release has a timer', async ({ page, api }) => {
  const { address } = shopJobs(api, functionRelease(id, 5, [shopHandlers.create], failed), live)
  await page.goto(address)
  await ask(page)
  await expect(question(page)).toContainText('with the settings of release 5.')
  await expect(question(page)).toContainText('failed runs of the releases before it')
})

test('a release that the page could not read is not deployed under the name of an older one', async ({
  page,
  api,
}) => {
  const { address, now } = shopJobs(api, live)
  await page.clock.install()
  await page.goto(address)
  // The page has read the releases. "More actions" alone does not say it, because a deletion needs none.
  await ask(page)
  await question(page).getByRole('button', { name: 'Cancel' }).click()
  // The function is read again, but its releases are not.
  now(release(5), release(4, replaced))
  let readable = false
  api.on('GET', releasesOf, () =>
    readable
      ? { body: [release(5), release(4, replaced)] }
      : { status: 503, body: { status: 503, title: 'Unavailable' } },
  )
  await page.clock.runFor(30000)
  await expect(page.getByText(/The releases could not be read/)).toBeVisible()
  await ask(page)
  await expect(question(page)).toContainText('with the settings of release 4. Release 5 stays live')
  await expect(question(page)).toContainText('The function has another release now.')
  await expect(confirm(page)).toBeDisabled()
  // The releases arrive while the question is open. It still names the older one.
  readable = true
  await page.clock.runFor(30000)
  await expect(page.getByText(/The releases could not be read/)).toHaveCount(0)
  await expect(question(page)).toContainText('with the settings of release 4.')
  await expect(confirm(page)).toBeDisabled()
  await question(page).getByRole('button', { name: 'Cancel' }).click()
  await ask(page)
  await expect(question(page)).toContainText('with the settings of release 5. Release 5 stays live')
  api.on('POST', command, () => accepted(6))
  await confirm(page).click()
  await expect(
    page.getByText('Release 6 of shop-jobs starts now, with the settings of release 5.'),
  ).toBeVisible()
  expect(api.requestsTo('POST', command)[0].headers['if-match']).toBe(`"${id}.5"`)
})

test('nothing is deployed while a release starts', async ({ page, api }) => {
  const { address, now } = shopJobs(api, release(5, starting), live)
  await page.goto(address)
  await ask(page)
  await expect(question(page)).toContainText('A release is starting.')
  await expect(confirm(page)).toBeDisabled()
  now(release(5), release(4, replaced))
  await expect(question(page)).not.toContainText('A release is starting.')
  await expect(confirm(page)).toBeEnabled()
})

for (const [name, answer, text] of [
  [
    'another release started first',
    refused(409, 'function-apps.pending-revision.exists'),
    'Another release started before this attempt, so no new release started.',
  ],
  [
    'somebody else changed the function',
    refused(412, 'function-apps.version-changed'),
    'Somebody else changed the function, so no new release started.',
  ],
  [
    'the answer was lost',
    { status: 502, body: {} },
    'vPole did not answer, so a new release may be starting already.',
  ],
] as const)
  test(`the question says that ${name}, and is not sent again`, async ({ page, api }) => {
    const { address, now } = shopJobs(api, live)
    api.on('POST', command, () => {
      now(release(5, starting), live)
      return answer
    })
    await page.goto(address)
    await ask(page)
    await confirm(page).click()
    await expect(question(page).getByRole('alert')).toContainText(text)
    // The page has read the function again, so the question is about an older release.
    await expect(confirm(page)).toBeDisabled()
    expect(api.requestsTo('POST', command)).toHaveLength(1)
  })

test('unsaved changes are not deployed, and stay', async ({ page, api }) => {
  const { address, now } = shopJobs(api, live)
  api.on('POST', command, () => {
    now(release(5), release(4, replaced))
    return accepted(5)
  })
  await page.goto(`${address}/configuration`)
  const image = page.getByLabel('Container image')
  await image.fill('registry.example.com/shop/jobs:3')
  await ask(page)
  await expect(question(page)).toContainText(
    'The unsaved changes on Configuration are not part of it and stay there.',
  )
  await confirm(page).click()
  await expect(page.getByText('Release 5 of shop-jobs starts now')).toBeVisible()
  await expect(image).toHaveValue('registry.example.com/shop/jobs:3')
  // The new release has the values that the edit began with, so there is nothing to choose.
  await expect(page.getByText(/Somebody else/)).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Save and roll out' })).toBeEnabled()
})

for (const theme of ['light', 'dark'] as const)
  test(`the question fits a phone and is readable, ${theme}`, async ({ page, api }) => {
    const { address } = shopJobs(api, release(5, starting), live)
    await useTheme(page, theme)
    await page.goto(address)
    await ask(page)
    for (const size of [desktop, mobile]) {
      await page.setViewportSize(size)
      await expectFitsViewport(page)
      await expectReadableText(question(page))
    }
  })
