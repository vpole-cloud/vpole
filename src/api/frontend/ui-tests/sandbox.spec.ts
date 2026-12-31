// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The sandbox answers from its own dev server, so these tests declare no answers. They fail when the
// console asks for something the sandbox does not know.
import type { Page, Request } from '@playwright/test'
import type { SandboxCatalog } from '../sandbox/browser'
import { sandboxResources } from '../sandbox/resources'
import { problemHeader } from '../sandbox/state'
import { planTasks } from '../src/modules/gitops/pages'
import { expect as baseExpect, test as base } from './support/fixtures'
import { expectReadableText } from './support/layout'
import { sandboxUrlVariable } from './support/globalSetup'
import { expectTenant, selectTenant, signOut } from './support/shell'

// The dev server compiles modules on first use, so its first pages are slower than a built console.
const expect = baseExpect.configure({ timeout: 15_000 })

/** The requests a page still waits for. */
const pending = new WeakMap<Page, Set<Request>>()

const test = base.extend<{ problems: string[] }>({
  baseURL: async ({}, use) => {
    await use(process.env[sandboxUrlVariable])
  },
  // Every problem of a run: an unhandled request, a contract mismatch, another host or a page error.
  problems: [
    async ({ page, baseURL }, use) => {
      const problems: string[] = []
      const waiting = new Set<Request>()
      pending.set(page, waiting)
      page.on('requestfinished', (request) => waiting.delete(request))
      page.on('requestfailed', (request) => waiting.delete(request))
      page.on('request', (request) => {
        waiting.add(request)
        if (!request.url().startsWith(baseURL!) && !request.url().startsWith('data:'))
          problems.push(`request to another host: ${request.url()}`)
      })
      page.on('response', (response) => {
        const problem = response.headers()[problemHeader]
        if (problem)
          problems.push(
            `${response.request().method()} ${response.url()}: ${decodeURIComponent(problem)}`,
          )
      })
      page.on('pageerror', (error) => problems.push(`page error: ${error.message}`))
      await use(problems)
      expect(problems).toEqual([])
    },
    { auto: true },
  ],
})

/** Chooses a sandbox option; every option except the API mode reloads the page. */
const select = async (page: Page, option: string, value: string) => {
  const form = page.getByRole('form', { name: 'Sandbox' })
  if (!(await form.isVisible())) await page.getByText('Sandbox', { exact: true }).click()
  const reloaded = option === 'API' ? undefined : page.waitForEvent('load')
  await form.getByLabel(option, { exact: true }).selectOption(value)
  await reloaded
}
const catalog = async (page: Page): Promise<SandboxCatalog> => {
  await expect.poll(() => page.evaluate(() => Boolean(window.__POLE_SANDBOX__))).toBe(true)
  return page.evaluate(() => window.__POLE_SANDBOX__!)
}

/** Waits until the console has everything it asked for, and expects no error on the screen. */
const expectLoaded = async (page: Page, what: string) => {
  const main = page.getByRole('main')
  await expect(main, what).not.toBeEmpty()
  await expect(
    main.getByText(/^(Loading|Starting|Checking).*…$/).filter({ visible: true }),
    what,
  ).toHaveCount(0)
  await expect.poll(() => pending.get(page)!.size, { message: `${what}: pending requests` }).toBe(0)
  await expect(main.getByRole('alert').filter({ visible: true }), what).toHaveCount(0)
}

/** Expects readable text on the whole loaded page in both themes, without loading it again. */
const expectReadableInBothThemes = async (page: Page, what: string) => {
  for (const theme of ['dark', 'light']) {
    await page.evaluate((value) => (document.documentElement.dataset.theme = value), theme)
    await test.step(`${what}, ${theme}`, () => expectReadableText(page.locator('.app-shell')))
  }
}

const resources = sandboxResources({ content: 'typical', deployments: 'healthy' })
/** One typical resource of each registered type. A new type needs one here and in the sandbox. */
const examples: Record<string, string> = {
  'pole/resource-group': resources.groups[0].id,
  'pole/web-service': resources.services[0].id,
  'pole/function-app': resources.functions[0].id,
  'pole/postgresql': resources.postgres[0].id,
  'pole/redis': resources.redis[0].id,
  'pole/seaweedfs': resources.seaweedFS[0].id,
  'pole/secret': resources.secrets[0].id,
  'pole/gitops-source': resources.sources[0].id,
  'pole/telemetry-destination': resources.telemetry.destinations[0].id,
  'pole/backup-destination': resources.backups.destinations[0].id,
  'pole/backup-policy': resources.backups.policies[0].id,
}

/**
 * Opens each view from the navigation, so the tenant and the loaded console stay as they are.
 * `hidden` names the views that no page offers now, for example because the user has no permission.
 */
const openViews = async (page: Page, access: 'tenant' | 'platform', hidden: string[] = []) => {
  const views = (await catalog(page)).views.filter((view) => !view.topBar && view.access === access)
  expect(views.map((view) => view.id)).toEqual(expect.arrayContaining(hidden))
  expect(views.length).toBeGreaterThan(hidden.length)
  for (const view of views) {
    // A view within another one is opened from there, and the menu marks the entry of the outer view.
    const entry = views.find((item) => item.id === view.within) ?? view
    const link = page
      .getByRole('navigation', { name: 'Primary' })
      .getByRole('link', { name: entry.label, exact: true })
    const inner = page.getByRole('main').locator(`a[href="${view.path}"]`)
    if (hidden.includes(view.id)) {
      if (view.within) {
        await link.click()
        await expectLoaded(page, entry.label)
        await expect(inner).toHaveCount(0)
      } else await expect(link).toHaveCount(0)
      continue
    }
    await link.click()
    if (view.within) await inner.click()
    await expect(page).toHaveURL(view.path)
    await expect(link).toHaveAttribute('aria-current', 'page')
    await expectLoaded(page, view.label)
    await expectReadableInBothThemes(page, view.label)
  }
}

test('every registered tenant view opens for the owner, also in the empty second tenant', async ({
  page,
}) => {
  test.setTimeout(120_000)
  await page.goto('/')
  await openViews(page, 'tenant')
  await selectTenant(page, 'tenant-b')
  await expectTenant(page, 'tenant-b')
  // The owner of Alpha is a Viewer in Beta, who can neither see activity nor connect accounts.
  await openViews(page, 'tenant', ['activity', 'connect-github'])
})

test('every registered platform view opens for the administrator', async ({ page }) => {
  await page.goto('/')
  await select(page, 'User', 'administrator')
  // The administrator has no tenant, so the console starts in the administration area.
  await expect(page).toHaveURL(/^[^?#]*\/admin\//)
  await openViews(page, 'platform', ['cluster-connect'])
  for (const address of ['medium', 'new?from=large']) {
    await page.goto(`/admin/compute-profiles/${address}`)
    await expectLoaded(page, address)
    await expectReadableInBothThemes(page, address)
  }
  // Only an installation without a cluster offers a connection.
  await page.goto('/admin/cluster')
  await select(page, 'Requirements', 'no-cluster')
  await page.getByRole('main').getByRole('link', { name: 'Connect the cluster' }).click()
  await expect(page).toHaveURL('/admin/cluster/connect')
  await expectLoaded(page, 'the connection of a cluster')
})

test('a reader without the role gets one explanation at every address of the area', async ({
  page,
}) => {
  const asked: string[] = []
  page.on('request', (request) => {
    const { pathname } = new URL(request.url())
    if (pathname.includes('/api/v1/platform/')) asked.push(pathname)
  })
  await page.goto('/')
  const views = (await catalog(page)).views.filter(({ access }) => access === 'platform')
  expect(views.length).toBeGreaterThan(3)
  const profiles = '/admin/compute-profiles'
  for (const address of [
    ...views.map(({ path }) => path),
    `${profiles}/new`,
    `${profiles}/medium`,
  ]) {
    await page.goto(address)
    await expect(page.getByRole('main'), address).toHaveText(
      'This page needs a platform administrator.Your account does not have this role.Open overview',
    )
  }
  await expect(
    page.getByRole('navigation', { name: 'Primary' }).getByRole('link', { name: 'Administration' }),
  ).toHaveCount(0)
  // Hiding a page is no protection, but a page that nobody may read must not ask for its data either.
  expect(asked).toEqual([])
})

test('the owner of a tenant who is also an administrator has both menus', async ({ page }) => {
  await page.goto('/')
  await select(page, 'User', 'owner-administrator')
  const menu = page.getByRole('navigation', { name: 'Primary' })
  await menu.getByRole('link', { name: 'Administration' }).click()
  await openViews(page, 'platform', ['cluster-connect'])
  await menu.getByRole('link', { name: 'Back to Alpha' }).click()
  await openViews(page, 'tenant')
})

test('the Guide and every article open', async ({ page }) => {
  await page.goto('/')
  const { articles, views } = await catalog(page)
  const [guide, ...others] = views.filter((view) => view.topBar)
  expect(others).toEqual([])
  await page.getByRole('banner').getByRole('link', { name: guide.label }).click()
  await expect(page).toHaveURL(guide.path)
  await expectLoaded(page, guide.label)
  await expectReadableInBothThemes(page, guide.label)
  for (const id of articles) {
    await page.goto(`${guide.path}/${id}`)
    await expect(page.getByRole('navigation', { name: 'On this page' })).toBeVisible()
    await expectLoaded(page, id)
    await expectReadableInBothThemes(page, id)
  }
})

test('the user without a tenant can open the example invitation', async ({ page }) => {
  await page.goto('/')
  await select(page, 'User', 'newcomer')
  await expect(page.getByRole('heading', { name: 'You have no tenant yet' })).toBeVisible()
  await page.goto('/invitations#token=example')
  await expect(page.getByRole('heading', { name: 'Join Alpha' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Accept invitation' })).toBeEnabled()
})

test('one resource of every registered type opens with all its sections', async ({ page }) => {
  test.setTimeout(120_000)
  await page.goto('/')
  const { views, resourceTypes } = await catalog(page)
  expect(resourceTypes.map((type) => type.id).sort()).toEqual(Object.keys(examples).sort())
  for (const { id, viewId } of resourceTypes) {
    const { path } = views.find((view) => view.id === viewId)!
    await page.goto(`${path}/${encodeURIComponent(examples[id])}`)
    await expectLoaded(page, id)
    await expectReadableInBothThemes(page, id)
    const sections = page.locator('[data-testid=section-links] a').filter({ visible: true })
    for (const name of await sections.allTextContents()) {
      await sections.getByText(name, { exact: true }).click()
      await expectLoaded(page, `${id}, ${name}`)
      await expectReadableInBothThemes(page, `${id}, ${name}`)
    }
  }
})

test('a function opens from every page that names it', async ({ page }) => {
  for (const [address, name] of [
    ['/resource-groups/group-apps', 'shop-jobs'],
    ['/resource-groups/group-apps/resources', 'shop-jobs'],
    ['/activity', 'shop-jobs'],
    ['/secrets/secret-db/used-by', 'shop-jobs'],
    ['/gitops/source-platform/resources', 'invoice-mail'],
  ]) {
    await page.goto(address)
    await expectLoaded(page, address)
    await page.getByRole('main').getByRole('link', { name }).first().click()
    await expect(page, address).toHaveURL(`/functions/fn-${name}`)
    await expect(page.getByRole('heading', { name, level: 1 })).toBeVisible()
  }
})

test('a run, a plan and every task of a GitOps source open', async ({ page }) => {
  test.setTimeout(90_000)
  await page.goto('/gitops')
  for (const [address, heading] of [
    ['source-shop/runs/run-shop-8', 'Run of commit'],
    ['source-billing/runs/run-billing-12', 'Run of commit'],
    ['source-shop/plans/plan-changes', 'Apply the branch'],
    ['source-shop/plans/plan-old', 'About this plan'],
    ...planTasks.map(({ id, title }) => [`source-shop/plans/new?task=${id}`, title]),
  ]) {
    await page.goto(`/gitops/${address}`)
    await expect(page.getByRole('heading', { name: heading }).first()).toBeVisible()
    await expectLoaded(page, address)
    await expectReadableInBothThemes(page, address)
  }
})

test('every create form opens with its choices', async ({ page }) => {
  test.setTimeout(90_000)
  await page.goto('/')
  const { views, resourceTypes } = await catalog(page)
  // The console cannot create a function yet (#534).
  for (const { id, viewId } of resourceTypes.filter(({ id }) => id !== 'pole/function-app')) {
    await page.goto(`${views.find((view) => view.id === viewId)!.path}/new`)
    await expectLoaded(page, `create ${id}`)
    await expectReadableInBothThemes(page, `create ${id}`)
    await expect(
      page.getByRole('main').locator('form').filter({ visible: true }).first(),
    ).toBeVisible()
  }
})

test('a created resource opens although nothing is stored', async ({ page }) => {
  await page.goto('/')
  await select(page, 'Content', 'empty')
  await page.goto('/resource-groups')
  await expect(page.getByRole('main').getByText('No resource groups yet')).toBeVisible()
  await page.goto('/resource-groups/new')
  await page.getByLabel('Name', { exact: true }).fill('new-group')
  await page.getByRole('button', { name: 'Create group' }).click()
  await expect(
    page.getByRole('main').getByRole('heading', { name: 'Applications' }).first(),
  ).toBeVisible()
})

test('a function can be created from the form', async ({ page }) => {
  await page.goto('/functions/new')
  await page.getByLabel('Container image').fill('ghcr.io/example/jobs:1.0.0')
  await page.getByLabel('Name', { exact: true }).fill('jobs')
  await page.getByLabel('Handler name').fill('report')
  await page.getByRole('radio', { name: 'Timer' }).check()
  await page.getByRole('button', { name: 'Create function' }).click()
  await expect(page).toHaveURL('/functions/fn-shop-jobs')
  await expect(page.getByText('jobs is created. Its first release starts now.')).toBeVisible()
})

test('the panel changes content, user and deployments', async ({ page }) => {
  await page.goto('/web-services')
  const names = page.getByTestId(/^resource-row-/)
  await expect(names).toHaveCount(5)

  await select(page, 'Content', 'many')
  await page.getByRole('main').getByRole('button', { name: 'Next page' }).click()
  await expect(page.getByRole('main').getByText('Page 2 of 9')).toBeVisible()
  await page.getByRole('main').getByPlaceholder('Find by name').fill('worker-60')
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()
  await expect(names).toHaveCount(1)

  await select(page, 'User', 'viewer')
  await expectTenant(page, 'tenant-a')
  // The search stays in the address, so a reload keeps it.
  await expect(names).toHaveCount(1)
  await expect(page.getByRole('link', { name: 'New service' })).toHaveCount(0)

  await select(page, 'Deployments', 'failed')
  await page.goto('/postgres/pg-orders')
  await expect(page.getByText('Reconciliation failed: ManifestInvalid')).toBeVisible()

  await select(page, 'Deployments', 'retrying')
  const status = page.getByTestId('deployment-status')
  await expect(status).toHaveText('Retrying')
  await expect(page.getByText('Failed attempts in a row: 2.')).toBeVisible()
  await select(page, 'Deployments', 'retrying-long')
  await expect(page.getByText('vPole keeps trying, but the problem lasts.')).toBeVisible()
})

test('the panel removes a requirement of the create forms', async ({ page }) => {
  await page.goto('/redis/new')
  await select(page, 'Requirements', 'no-profile')
  await expect(page.getByText('No storage profile is available for Redis.')).toBeVisible()
  await select(page, 'Requirements', 'no-target')
  await expect(page.getByText('New applications are paused')).toBeVisible()
})

test('a failing API takes effect without a reload and keeps the console signed in', async ({
  page,
}) => {
  await page.goto('/web-services')
  await expect(page.getByTestId(/^resource-row-/)).toHaveCount(5)
  await select(page, 'API', 'failing')
  await page.getByRole('main').getByPlaceholder('Find by name').fill('checkout')
  await page.getByRole('main').getByRole('button', { name: 'Search', exact: true }).click()
  await expect(page.getByText('The sandbox API is set to fail.').first()).toBeVisible()
  await page.reload()
  await expectTenant(page, 'tenant-a')
})

test('switching to the empty second tenant shows its own content', async ({ page }) => {
  await page.goto('/postgres')
  await expect(page.getByRole('link', { name: 'orders-primary' })).toBeVisible()
  await selectTenant(page, 'tenant-b')
  await expect(page.getByRole('link', { name: 'orders-primary' })).toHaveCount(0)
  await expectLoaded(page, 'Beta')
})

test('signing out and in again works', async ({ page }) => {
  await page.goto('/')
  await signOut(page)
  await page.getByRole('link', { name: 'Sign in' }).click()
  await expect(page.getByRole('button', { name: /^User menu: / })).toBeVisible()
})

test('a request without a fake answer is reported in the panel', async ({ page, problems }) => {
  const otherTab = await page.context().newPage()
  await otherTab.goto('/')
  await page.goto('/')
  await expectTenant(page, 'tenant-a')
  const status = await page.evaluate(() =>
    fetch('/api/v1/not-in-the-sandbox?page=2').then((response) => response.status),
  )
  expect(status).toBe(501)
  const report = page.getByRole('list', { name: 'Fake API problems' })
  await expect(report).toContainText('GET /api/v1/not-in-the-sandbox?page=2')
  await expect(otherTab.getByText('fake API problems')).toHaveCount(0)
  await expect.poll(() => problems.length).toBe(1)
  expect(problems.splice(0)[0]).toContain(
    'without a declared answer:\nGET /api/v1/not-in-the-sandbox?page=2',
  )
})

test('the component page shows every state in both themes', async ({ page }) => {
  await page.goto('/sandbox/components')
  for (const theme of ['light', 'dark']) {
    const frame = page.frameLocator(`iframe[title="Components, ${theme}"]`)
    await expect(frame.locator('html')).toHaveAttribute('data-theme', theme)
    await expect(frame.getByRole('heading', { name: `Shared components, ${theme}` })).toBeVisible()
    await expectReadableText(frame.locator('body'))
    const deployments = frame.getByRole('region', { name: 'Deployment, health and operations' })
    for (const text of ['Ready', 'Rollout in progress', 'Not ready', 'Readiness unavailable'])
      await expect(
        deployments.getByTestId('readiness-status').getByText(text, { exact: true }).first(),
      ).toBeVisible()
    await frame.getByRole('button', { name: 'Example menu' }).click()
    await expect(frame.getByRole('menuitemradio', { name: /^First/, checked: true })).toBeFocused()
    await page.keyboard.press('Escape')
    await frame.getByRole('button', { name: 'Open: ready' }).click()
    await expect(frame.getByRole('dialog', { name: 'Delete checkout?' })).toBeVisible()
    await frame.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
  }
})
