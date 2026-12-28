// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import { deploymentScenes, deploymentsOf, type DeploymentScene } from './support/deployments'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { ada, alpha, groupMemberOf, memberOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

/** A sentence that "Running now" has to show in each scene. */
const says: Record<DeploymentScene, string> = {
  succeeded: 'Release14',
  building: 'A newer build is running: Speed up the cart query',
  failedBuild: 'A newer build failed: Speed up the cart query',
  failedRollout: 'Release 15 did not start.',
  failedButRuns: 'Release 15 runs, but its deployment failed.',
  failedCheck: 'Release14',
  rollingOut: 'Release 15 is starting. The application has not answered',
  managedByGit: 'Release14',
  withoutBuilds: 'Commit4f1c9ab',
  fromImage: 'Release14',
  publicAddress: 'Release14',
  empty: 'This service does not run yet.',
}

for (const scene of Object.keys(deploymentScenes) as DeploymentScene[])
  for (const theme of ['light', 'dark'] as const)
    test(`overview, ${scene}, ${theme}: readable and as wide as the screen`, async ({
      page,
      api,
    }) => {
      memberOf(api, alpha)
      const { overview } = deploymentsOf(api, scene)
      await useTheme(page, theme)
      await page.goto(overview)
      const main = page.getByRole('main')
      await expect(main.getByRole('region', { name: 'Running now' })).toContainText(says[scene])
      await expect(main.getByRole('region', { name: 'Uses' })).toContainText('checkout-db')
      await expectReadableText(main)
      for (const size of [mobile, desktop]) {
        await page.setViewportSize(size)
        await expectFitsViewport(page)
      }
    })

test('the overview leads to the failed build by keyboard, and Back returns', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { overview, address, changes } = deploymentsOf(api, 'failedBuild')
  await page.goto(overview)
  await page.getByRole('link', { name: 'Speed up the cart query' }).focus()
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(new RegExp(`${address}/${changes[0].id}$`))
  await page.goBack()
  await expect(page).toHaveURL(new RegExp(`${overview}$`))
  await expect(page.getByRole('region', { name: 'Running now' })).toBeVisible()
})

test('a viewer sees what runs, but no way to change it', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  const { overview } = deploymentsOf(api, 'publicAddress')
  await page.goto(overview)
  const address = page.getByRole('region', { name: 'Address' })
  await expect(address.getByRole('link')).toHaveText(['https://checkout.example.com'])
  await expect(page.getByRole('link', { name: 'Connect a resource' })).toHaveCount(0)
})

test('a release that failed for good is explained once, in words', async ({ page, api }) => {
  memberOf(api, alpha)
  const { overview } = deploymentsOf(api, 'failedRollout')
  await page.goto(overview)
  await expect(page.getByRole('alert')).toContainText(
    'The deployment of release 15 failed. The saved registry credential does not belong to the registry of the image. vPole does not retry this failure.',
  )
  await expect(page.getByText('RegistryCredentialMismatch')).toHaveCount(0)
  await expect(page.getByText('The saved registry credential')).toHaveCount(1)
})

test('a release that runs although its deployment failed is not said to have failed to start', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { overview } = deploymentsOf(api, 'failedButRuns')
  await page.goto(overview)
  await expect(page.getByRole('region', { name: 'Running now' })).toContainText(
    'Release 15 runs, but its deployment failed.',
  )
  await expect(page.getByRole('alert')).toContainText('The deployment of release 15 failed.')
  await expect(page.getByText('did not start')).toHaveCount(0)
})

test('a running release whose last check failed is not said to have failed to start', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { overview } = deploymentsOf(api, 'failedCheck')
  await page.goto(overview)
  await expect(page.getByRole('alert')).toContainText(
    'Release 14 was applied, but the last check of it failed. Kubernetes already has a network rule',
  )
  await expect(page.getByText('did not start')).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Running now' })).toContainText('Release14')
})

const repository = 'example-organisation/payments-gateway'

test('the overview names the repository and the branch that a service is built from', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  const { overview } = deploymentsOf(api, 'succeeded')
  await page.goto(overview)
  const running = page.getByRole('region', { name: 'Running now' })
  await expect(running).toContainText(`Source${repository}, branch main`)
  await expect(running.getByRole('link', { name: repository })).toHaveAttribute(
    'href',
    `https://github.com/${repository}`,
  )
})

test('a service that waits for its first build names its repository too', async ({ page, api }) => {
  memberOf(api, alpha)
  const { overview } = deploymentsOf(api, 'empty')
  await page.goto(overview)
  await expect(page.getByRole('region', { name: 'Running now' })).toContainText(
    `Source${repository}, branch main`,
  )
})

test('a member who may not read Git connections sees "Git" and the commit, without an error', async ({
  page,
  api,
}) => {
  const { overview, service } = deploymentsOf(api, 'succeeded')
  groupMemberOf(api, alpha, { [service.resourceGroupId]: 'Viewer' })
  await page.goto(overview)
  const running = page.getByRole('region', { name: 'Running now' })
  await expect(running.getByRole('definition').filter({ hasText: /^Git$/ })).toBeVisible()
  await expect(running).toContainText('Commit4f1c9ab')
  await expect(page.getByRole('alert')).toHaveCount(0)
  expect(api.requests.filter(({ path }) => path === '/api/v1/source-repositories')).toEqual([])
})

test('a failed read of the repository leaves the rest of the overview', async ({ page, api }) => {
  memberOf(api, alpha)
  const { overview } = deploymentsOf(api, 'succeeded')
  api.on('GET', '/api/v1/source-repositories', () => ({
    status: 503,
    body: { status: 503, title: 'The database did not answer.' },
  }))
  await page.goto(overview)
  const running = page.getByRole('region', { name: 'Running now' })
  await expect(running).toContainText('SourceGit. The repository could not be read.')
  await expect(running).toContainText('Release14')
})

test('a service that runs an image has no source', async ({ page, api }) => {
  memberOf(api, alpha)
  const { overview } = deploymentsOf(api, 'fromImage')
  await page.goto(overview)
  const running = page.getByRole('region', { name: 'Running now' })
  await expect(running).toContainText('Release14')
  await expect(running.getByText('Source', { exact: true })).toHaveCount(0)
})
