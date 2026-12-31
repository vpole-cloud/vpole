// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectSelectedSectionVisible,
  mobile,
  namesSection,
  useTheme,
} from './support/layout'
import {
  auditPage,
  domainZone,
  hostnameUsage,
  resourceGroup,
  serviceWorkspace,
  webService,
} from './support/resources'
import {
  secretProjection,
  secretRotationRecord,
  secretUsage,
  tenantSecret,
} from './support/secrets'
import { ada, alpha, memberOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test.describe('every Secret and domain zone screen fits desktop and phone', () => {
  const group = resourceGroup('group-apps', { name: 'Applications' })
  const service = webService('svc', group, { name: 'payments-gateway-for-the-europe-west-region' })
  const deployment = service.placement
  const secret = tenantSecret('secret-db', group, {
    name: 'payments-database-credentials-for-the-europe-west-cluster',
    keyNames: ['DATABASE_PASSWORD', 'DATABASE_USER_NAME_WITH_A_VERY_LONG_KEY'],
    currentVersion: 3,
    revision: 3,
  })
  const workspace = (view: string, id: string, section?: string) =>
    `/${view}/${id}${section ? `/${section}` : ''}`

  const screens: Record<
    string,
    { url: string; heading: string; ready?: string; open?: (page: Page) => Promise<void> }
  > = {
    'secret catalog': { url: '/secrets', heading: 'Secrets' },
    'secret create': { url: '/secrets/new', heading: 'New secret' },
    'secret overview': { url: workspace('secrets', secret.id, 'overview'), heading: secret.name },
    'secret values': {
      url: workspace('secrets', secret.id, 'values'),
      heading: 'Replace all values',
    },
    'secret users': {
      url: workspace('secrets', secret.id, 'used-by'),
      heading: secret.name,
      ready: 'PAYMENTS_DATABASE_PASSWORD_FOR_THE_PRIMARY_REGION',
    },
    'secret deliveries': {
      url: workspace('secrets', secret.id),
      heading: secret.name,
      ready: 'ProjectionRejectedBecauseTheTargetNamespaceIsTerminating',
      open: (page) => page.getByText('Deployment details').click(),
    },
    'secret activity': {
      url: workspace('secrets', secret.id, 'activity'),
      heading: secret.name,
      ready: 'replaced the values of the secret',
    },
    'domain catalog': { url: '/domains', heading: 'Domain zones' },
    'domain reservation': {
      url: '/domains/new',
      heading: 'Reserve a domain zone',
    },
    'domain zone ownership': {
      url: workspace('domains', domainZone.id),
      heading: domainZone.domain,
      ready: service.name,
    },
    'domain zone activity': {
      url: workspace('domains', domainZone.id, 'activity'),
      heading: domainZone.domain,
      ready: 'created the domain zone',
    },
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, screen] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        memberOf(api, alpha)
        serviceWorkspace(api, group, [service])
        api.json('GET', '/api/v1/secrets', { items: [secret], nextCursor: null })
        api.json('GET', `/api/v1/secrets/${secret.id}`, secret)
        api.onlyFor(
          'GET',
          '/api/v1/audit-records/resource',
          (request) => request.query.get('resourceId') === secret.id,
          () => ({ body: auditPage([secretRotationRecord(secret)]) }),
        )
        api.json('GET', `/api/v1/secrets/${secret.id}/usage`, [
          secretUsage(service, 'PAYMENTS_DATABASE_PASSWORD_FOR_THE_PRIMARY_REGION'),
        ])
        api.json('GET', `/api/v1/secrets/${secret.id}/projections`, [
          secretProjection(deployment, {
            desiredVersion: 3,
            appliedVersion: 2,
            health: 'Failed',
            failureCode: 'ProjectionRejectedBecauseTheTargetNamespaceIsTerminating',
          }),
        ])
        api.json('GET', `/api/v1/domain-zones/${domainZone.id}`, domainZone)
        api.on('GET', `/api/v1/domain-zones/${domainZone.id}/bindings`, (request) => ({
          body: {
            items: [hostnameUsage(service, group)],
            totalCount: 1,
            pageNumber: Number(request.query.get('pageNumber') ?? 1),
            pageSize: Number(request.query.get('pageSize') ?? 25),
          },
        }))

        await page.goto(screen.url)
        await screen.open?.(page)
        await expect(
          page
            .getByRole('main')
            .getByRole('heading', { name: screen.heading, exact: true })
            .first(),
        ).toBeVisible()
        if (screen.ready)
          await expect(page.getByRole('main').getByText(screen.ready).first()).toBeVisible()

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
          if (namesSection(screen.url)) await expectSelectedSectionVisible(page)
        }
      })
})

const apps = resourceGroup('group-apps', { name: 'Applications' })
const checkout = webService('svc-checkout', apps, { name: 'checkout' })
const root = '/api/v1/secrets/secret-db'
/** A change names the secret; only reads use its ID. */
const named = '/api/v1/secrets/database'

/** A tenant with one Secret that checkout uses; `become` changes what the API answers from then on. */
const world = (api: FakePoleApi, changes: Record<string, unknown> = {}) => {
  let secret = tenantSecret('secret-db', apps, { name: 'database', ...changes })
  let projection: Record<string, unknown> = {}
  let usage = [secretUsage(checkout)]
  memberOf(api, alpha)
  serviceWorkspace(api, apps, [checkout])
  api.on('GET', '/api/v1/secrets', () => ({ body: { items: [secret], nextCursor: null } }))
  api.on('GET', root, () => ({ body: secret }))
  api.on('GET', `${root}/usage`, () => ({ body: usage }))
  api.on('GET', `${root}/projections`, () => ({
    body: usage.length
      ? [
          secretProjection(checkout.placement, {
            desiredVersion: secret.currentVersion,
            appliedVersion: secret.currentVersion,
            ...projection,
          }),
        ]
      : [],
  }))
  api.json('GET', '/api/v1/audit-records/resource', auditPage([]))
  api.on('POST', '/api/v1/secrets', () => ({
    status: 201,
    body: { id: secret.id, revision: secret.revision },
  }))
  const save = (changes: Record<string, unknown> = {}) => {
    secret = { ...secret, ...changes, revision: secret.revision + 1 }
    return { id: secret.id, revision: secret.revision }
  }
  api.on('PUT', `${named}/values`, () => ({
    body: save({ currentVersion: secret.currentVersion + 1, missingValueKeys: [] }),
  }))
  api.on('DELETE', `${named}/bindings/checkout-database`, () => {
    usage = []
    save()
    return { status: 204 }
  })
  return {
    deliver: (changes: Record<string, unknown>) => (projection = changes),
    become: (changes: Record<string, unknown>) => (secret = { ...secret, ...changes }),
  }
}
/** Everything that could keep a value after its form is gone. */
const kept = (page: Page) =>
  page.evaluate(
    () =>
      document.documentElement.outerHTML +
      [...document.querySelectorAll<HTMLInputElement>('input, textarea')]
        .map((input) => input.value)
        .join() +
      JSON.stringify({ ...localStorage, ...sessionStorage }) +
      location,
  )

test('the keyboard is enough to create a secret, and Back leaves its page', async ({
  page,
  api,
}) => {
  world(api)
  const main = page.getByRole('main')
  await page.goto('/secrets')
  await main.getByRole('link', { name: 'New secret' }).focus()
  await page.keyboard.press('Enter')
  await expect(main.getByText('Defaults: default scope.')).toBeVisible()
  await main.getByLabel('Name', { exact: true }).focus()
  await page.keyboard.type('database')
  await main.getByRole('textbox', { name: 'Key 1' }).focus()
  await page.keyboard.type('DATABASE_PASSWORD')
  await page.keyboard.press('Tab')
  await page.keyboard.type('not-a-real-value')
  await page.keyboard.press('Enter')

  await expect(page).toHaveURL('/secrets/secret-db')
  await expect(main.getByRole('heading', { name: 'database', exact: true })).toBeVisible()
  const [{ body }] = api.requestsTo('POST', '/api/v1/secrets')
  expect(body).toEqual({
    name: 'database',
    purpose: '',
    resourceGroup: 'Applications',
    isolationScope: expect.any(String),
    values: { DATABASE_PASSWORD: 'not-a-real-value' },
  })
  expect(await kept(page)).not.toContain('not-a-real-value')
  await page.goBack()
  await expect(page).toHaveURL('/secrets')
})

test('the status follows a delivery and does not change its word during another attempt', async ({
  page,
  api,
}) => {
  const { deliver } = world(api, { currentVersion: 2 })
  deliver({ health: 'Failed', appliedVersion: 1, failureCode: 'TransportUnavailable' })
  const main = page.getByRole('main')
  const status = main.getByTestId('secret-status')
  await page.goto('/secrets/secret-db')
  await expect(status).toHaveText('Retrying')
  await expect(main.getByText('checkout did not get version 2.')).toBeVisible()

  deliver({ health: 'Pending', appliedVersion: 1 })
  const reads = () => api.requestsTo('GET', `${root}/projections`).length
  const before = reads()
  await expect.poll(reads, { timeout: 15_000 }).toBeGreaterThan(before + 1)
  await expect(status).toHaveText('Retrying')

  deliver({ health: 'Failed', appliedVersion: 1, failureCode: 'TargetDisabled' })
  await expect(status).toHaveText('Delivery failed')
  deliver({ health: 'Ready', appliedVersion: 2 })
  await expect(status).toHaveText('Delivered')
  await expect(main.getByText('did not get version')).toHaveCount(0)
})

test('entered values are confirmed before leaving and gone after another section', async ({
  page,
  api,
}) => {
  world(api)
  const main = page.getByRole('main')
  const value = main.getByLabel('Value 1', { exact: true })
  await page.goto('/secrets/secret-db/values')
  await value.fill('not-a-real-value')
  await main.getByRole('link', { name: 'Secrets', exact: true }).click()
  const question = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
  await question.getByRole('button', { name: 'Cancel' }).click()
  await expect(page).toHaveURL('/secrets/secret-db/values')
  await expect(value).toHaveValue('not-a-real-value')

  const sections = main.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Used by' }).click()
  await expect(page).toHaveURL('/secrets/secret-db/used-by')
  expect(await kept(page)).not.toContain('not-a-real-value')
  await page.goBack()
  await expect(value).toHaveValue('')
  await expect(main.getByText('The values were cleared because you left the form.')).toBeVisible()
  await page.reload()
  await expect(value).toHaveValue('')
  await expect(sections.getByRole('link', { name: 'Values' })).toHaveAttribute(
    'aria-current',
    'page',
  )
})

test('a pasted certificate keeps its lines, hidden and shown, with the keyboard alone', async ({
  page,
  api,
}) => {
  const certificate = (body: string) =>
    `-----BEGIN CERTIFICATE-----\n${body}\n-----END CERTIFICATE-----\n`
  const bundle = certificate('not-a-real-root') + certificate('not-a-real-intermediate')
  world(api)
  const main = page.getByRole('main')
  const value = main.getByLabel('Value 1', { exact: true })
  const press = (key: string) => page.keyboard.press(key)
  await page.goto('/secrets/new')
  await main.getByLabel('Name', { exact: true }).fill('authority')
  await main.getByRole('textbox', { name: 'Key 1' }).fill('ca')

  // The clipboard gets its text from the shown field.
  await main.getByRole('button', { name: 'Show value 1' }).focus()
  await press('Enter')
  await expect(main.getByRole('button', { name: 'Hide value 1' })).toBeFocused()
  await value.fill(bundle)
  await press('ControlOrMeta+a')
  await press('ControlOrMeta+x')
  await expect(value).toHaveValue('')
  await press('Tab')
  await press('Enter')
  await expect(main.getByRole('button', { name: 'Show value 1' })).toBeFocused()

  await press('Shift+Tab')
  await expect(value).toBeFocused()
  await press('ControlOrMeta+v')
  await expect(value).toHaveAccessibleDescription(/^6 lines\./)
  expect(await kept(page)).not.toContain('not-a-real')
  // A key changes nothing, and the same value in its place is still a whole one.
  await page.keyboard.type('x')
  await press('ControlOrMeta+v')
  await expect(value).toHaveAccessibleDescription(/^6 lines\./)
  await press('Tab')
  await press('Enter')
  await expect(value).toHaveValue(bundle)
  await expectFitsViewport(page)
  await page.setViewportSize(mobile)
  await expectFitsViewport(page)
  await press('Enter')
  await press('Shift+Tab')
  await press('Enter')

  await expect(page).toHaveURL('/secrets/secret-db')
  const [{ body }] = api.requestsTo('POST', '/api/v1/secrets')
  expect(body).toMatchObject({ name: 'authority', values: { ca: bundle } })
  expect(await kept(page)).not.toContain('not-a-real')
})

test('values copied one by one from another window stay, but not longer than five minutes', async ({
  page,
  api,
}) => {
  // The test browser always reports the focus, so the page is told when another window has it.
  await page.addInitScript(() => {
    let focused = true
    document.hasFocus = () => focused
    for (const type of ['blur', 'focus'])
      window.addEventListener(
        type,
        (event) => {
          if (event.target === window) focused = type === 'focus'
        },
        true,
      )
  })
  const switchWindow = (event: 'blur' | 'focus') =>
    page.evaluate((type) => window.dispatchEvent(new Event(type)), event)
  world(api, { keyNames: ['DATABASE_PASSWORD', 'DATABASE_USER'] })
  await page.clock.install()
  const main = page.getByRole('main')
  const value = (row: number) => main.getByLabel(`Value ${row}`, { exact: true })
  await page.goto('/secrets/secret-db/values')
  await expect(main.getByText('You can switch to another window to copy values.')).toBeVisible()
  await value(1).fill('not-a-real-value')
  await switchWindow('blur')
  await page.clock.runFor('04:00')
  await switchWindow('focus')
  await value(2).fill('not-a-real-user')
  await switchWindow('blur')
  await page.clock.runFor('04:00')
  await switchWindow('focus')
  await main.getByRole('button', { name: 'Replace values' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Replace values' }).click()
  await expect(page.getByText('Version 2 was saved.')).toBeVisible()
  expect(api.requestsTo('PUT', `${named}/values`)[0].body).toMatchObject({
    values: { DATABASE_PASSWORD: 'not-a-real-value', DATABASE_USER: 'not-a-real-user' },
  })

  await value(1).fill('not-a-real-value')
  await switchWindow('blur')
  await page.clock.runFor('05:00')
  await expect(value(1)).toHaveValue('')
  await expect(
    main.getByText('The values were cleared because you were away from this window for 5 minutes.'),
  ).toBeVisible()
  expect(await kept(page)).not.toContain('not-a-real')
})

test('values replaced by somebody else must be checked before they are replaced again', async ({
  page,
  api,
}) => {
  const { become } = world(api)
  api.problem('PUT', `${named}/values`, 412, {
    code: 'secrets.version-changed',
    detail: 'The version changed.',
  })
  const main = page.getByRole('main')
  await page.goto('/secrets/secret-db/values')
  await main.getByLabel('Value 1', { exact: true }).fill('not-a-real-value')
  await main.getByRole('button', { name: 'Replace values' }).click()
  become({ currentVersion: 5, revision: 7 })
  await page.getByRole('dialog').getByRole('button', { name: 'Replace values' }).click()
  await expect(main.getByText('The secret was changed after you opened this form.')).toBeVisible()
  await expect(main.getByRole('button', { name: 'Replace values' })).toBeDisabled()

  api.on('PUT', `${named}/values`, () => {
    become({ currentVersion: 6, revision: 8 })
    return { body: { id: 'secret-db', revision: 8 } }
  })
  await main.getByRole('button', { name: 'Load the current version' }).click()
  await expect(main.getByText('This is version 5 now')).toBeVisible()
  await main.getByRole('button', { name: 'Replace values' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Replace values' }).click()
  await expect(page.getByText('Version 6 was saved.')).toBeVisible()
  expect(
    api.requestsTo('PUT', `${named}/values`).map(({ headers }) => headers['if-match']),
  ).toEqual(['"secret-db.1"', '"secret-db.7"'])
})

test('a new user of the secret does not cost the entries of somebody else', async ({
  page,
  api,
}) => {
  const { become } = world(api)
  api.problem('PUT', `${named}/values`, 412, {
    code: 'secrets.version-changed',
    detail: 'The version changed.',
  })
  const main = page.getByRole('main')
  await page.goto('/secrets/secret-db/values')
  await main.getByLabel('Value 1', { exact: true }).fill('not-a-real-value')
  await main.getByRole('button', { name: 'Replace values' }).click()
  become({ revision: 2 })
  await page.getByRole('dialog').getByRole('button', { name: 'Replace values' }).click()
  await expect(main.getByText('The stored values are the same')).toBeVisible()
  await expect(main.getByRole('button', { name: 'Load the current version' })).toHaveCount(0)

  api.on('PUT', `${named}/values`, () => {
    become({ currentVersion: 2, revision: 3 })
    return { body: { id: 'secret-db', revision: 3 } }
  })
  await main.getByRole('button', { name: 'Replace values' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Replace values' }).click()
  await expect(page.getByText('Version 2 was saved.')).toBeVisible()
  expect(
    api.requestsTo('PUT', `${named}/values`).map(({ headers }) => headers['if-match']),
  ).toEqual(['"secret-db.1"', '"secret-db.2"'])
})

test('a secret from Git asks only for the values of its declared keys', async ({ page, api }) => {
  world(api, {
    currentVersion: 0,
    missingValueKeys: ['DATABASE_PASSWORD'],
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://example.com/platform',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  const main = page.getByRole('main')
  await page.goto('/secrets/secret-db')
  await expect(main.getByTestId('secret-status')).toHaveText('Values missing')
  await main.getByRole('link', { name: 'Supply values' }).first().click()
  await expect(main.getByRole('button', { name: /Add key|Remove/ })).toHaveCount(0)
  await main.getByLabel('DATABASE_PASSWORD', { exact: true }).fill('not-a-real-value')
  await main.getByRole('button', { name: 'Supply values' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Replace values' }).click()
  await expect(page.getByText('Version 1 was saved.')).toBeVisible()
  await expect(main.getByTestId('secret-status')).toHaveText('Delivered')
})

test('access is removed with the keyboard on a phone, and then the secret can be deleted', async ({
  page,
  api,
}) => {
  world(api)
  api.on('DELETE', named, () => ({ status: 204 }))
  await page.setViewportSize(mobile)
  const main = page.getByRole('main')
  await page.goto('/secrets/secret-db/used-by')
  const remove = main.getByRole('button', { name: 'Remove access of checkout' })
  await expect(remove).toBeInViewport({ ratio: 1 })
  await remove.focus()
  await page.keyboard.press('Enter')
  const question = page.getByRole('dialog', { name: 'Remove access of checkout?' })
  await question.getByRole('button', { name: 'Remove access' }).focus()
  await page.keyboard.press('Enter')
  await expect(main.getByText('No resource uses this secret yet.')).toBeVisible()
  await expect(main.getByTestId('secret-status')).toHaveText('Not used')

  await main.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete secret' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Delete secret' }).click()
  await expect(page).toHaveURL('/secrets')
  await expect(page.getByText('database was deleted.')).toBeVisible()
})
