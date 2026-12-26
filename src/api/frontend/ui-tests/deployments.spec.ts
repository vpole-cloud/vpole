// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import { deploymentScenes, deploymentsOf, type DeploymentScene } from './support/deployments'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { ada, alpha, memberOf } from './support/world'

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  memberOf(api, alpha)
})

/** A sentence that each scene has to show on its list. */
const says: Record<DeploymentScene, string> = {
  succeeded: '2 of 2 instances ready',
  building: 'building the image',
  failedBuild: 'BuildKit could not pull a required base image.',
  failedRollout: 'credential does not belong to the registry of the image',
  rollingOut: 'Release 14 still serves requests.',
  managedByGit: 'Git manages this configuration.',
  withoutBuilds: 'Your access does not include builds here.',
  fromImage: 'Roll back to this',
  publicAddress: 'checkout.example.com',
  empty: 'Deploy latest commit',
}

for (const scene of Object.keys(deploymentScenes) as DeploymentScene[])
  for (const theme of ['light', 'dark'] as const)
    test(`deployments, ${scene}, ${theme}: readable and as wide as the screen`, async ({
      page,
      api,
    }) => {
      const { address } = deploymentsOf(api, scene)
      await useTheme(page, theme)
      await page.goto(address)
      const main = page.getByRole('main')
      await expect(main).toContainText(says[scene])
      await expectReadableText(main)
      for (const size of [mobile, desktop]) {
        await page.setViewportSize(size)
        await expectFitsViewport(page)
      }
    })

test('a deployment opens and closes by keyboard, and Reload and Back keep the place', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'failedBuild')
  await page.goto(address)
  const heading = page.getByRole('link', { name: 'Speed up the cart query' })
  await heading.focus()
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(new RegExp(`${address}/${changes[0].id}$`))
  await expect(page.getByLabel('Captured build output')).toContainText('failed to pull')
  await expectReadableText(page.getByRole('main'))
  await page.reload()
  await expect(page.getByLabel('Captured build output')).toContainText('failed to pull')
  await page.goBack()
  await expect(page).toHaveURL(new RegExp(`${address}$`))
  await expect(heading).toBeVisible()
})

test('no build starts while another one runs, and the page leads to that one', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'building')
  await page.goto(address)
  const button = page.getByRole('button', { name: 'Deploy latest commit' })
  await expect(button).toBeDisabled()
  await expect(button).toHaveAccessibleDescription('A build is running.')
  await page.getByRole('link', { name: 'A build is running.' }).click()
  await expect(page).toHaveURL(new RegExp(`${address}/${changes[0].id}$`))
})

test('a rollback asks first, and its button follows the facts on a phone', async ({
  page,
  api,
}) => {
  const { address } = deploymentsOf(api, 'fromImage')
  await page.setViewportSize(mobile)
  await page.goto(address)
  const row = page.getByTestId('change-release-13')
  const button = row.getByRole('button', { name: 'Roll back to this: release 13' })
  const [action, facts] = await Promise.all([
    button.boundingBox(),
    row.getByText('Release 13, vera').boundingBox(),
  ])
  expect(action!.y).toBeGreaterThanOrEqual(facts!.y + facts!.height)
  await button.focus()
  await page.keyboard.press('Enter')
  const dialog = page.getByRole('dialog', { name: 'Roll back to release 13?' })
  await expect(dialog).toContainText('do not change back')
  await expectReadableText(dialog)
  await expectFitsViewport(page)
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
})
