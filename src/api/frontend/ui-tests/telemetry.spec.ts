// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  auditPage,
  defaultIsolationScope,
  resourceGroup,
  serviceWorkspace,
  webService,
} from './support/resources'
import { tenantSecret } from './support/secrets'
import { ada, alpha, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const scope = defaultIsolationScope(group)
const checkout = webService('svc-checkout', group, { name: 'checkout-of-the-europe-west-region' })
const token = tenantSecret('secret-token', group, {
  name: 'telemetry-token',
  keyNames: ['authorization'],
})
const now = Date.parse('2026-12-29T12:00:00Z')
const ago = (minutes: number) => new Date(now - minutes * 60_000).toISOString()
const failing = { state: 'Failing', reason: 'DestinationError', sinceUtc: ago(20) }
const unused = {
  state: 'NotUsed',
  reason: null,
  sinceUtc: null,
  checkedAtUtc: ago(1),
  logs: null,
  metrics: null,
  traces: null,
}
const destination = (changes: Record<string, unknown> = {}) => ({
  id: 'otlp-main',
  name: 'main-otlp',
  resourceGroupId: group.id,
  isolationScopeId: scope.id,
  settings: {
    kind: 'External',
    endpoint: 'https://telemetry-collector.europe-west.example.net/otlp',
    protocol: 'HttpProtobuf',
    headers: [{ name: 'Authorization', value: { secretId: token.id, key: 'authorization' } }],
    tls: { mode: 'SystemTrust' },
  },
  revision: 1,
  createdAtUtc: ago(1000),
  updatedAtUtc: ago(1000),
  delivery: {
    ...failing,
    checkedAtUtc: ago(0),
    logs: { ...failing, lastAcceptedAtUtc: ago(21) },
    metrics: null,
    traces: { state: 'Delivering', reason: null, sinceUtc: ago(90), lastAcceptedAtUtc: ago(0) },
  },
  usedBy: { groupDefaults: 0, firstGroupIds: [], resources: 1, hiddenUsers: false },
  gitOps: null,
  ...changes,
})
const root = '/api/v1/telemetry/destinations'

const world = (api: FakePoleApi, first = destination()) => {
  let known = [first]
  let secrets = [token]
  memberOf(api, alpha)
  serviceWorkspace(api, group, [checkout])
  api.on('GET', '/api/v1/secrets', () => ({ body: { items: secrets, nextCursor: null } }))
  api.on('POST', '/api/v1/secrets', () => {
    const created = tenantSecret('secret-new', group, {
      name: 'new-token',
      keyNames: ['authorization'],
    })
    secrets = [...secrets, created]
    return { status: 201, body: { id: created.id, revision: created.revision } }
  })
  api.on('GET', root, () => ({
    body: { items: known, totalCount: known.length, pageNumber: 1, pageSize: 20 },
  }))
  api.on('GET', `${root}/${first.id}`, () => ({ body: known[0] }))
  api.json('GET', `${root}/${first.id}/users`, {
    visible: {
      items: [
        {
          kind: 'Resource',
          resourceType: 'pole/web-service',
          resourceId: checkout.id,
          name: checkout.name,
          resourceGroupId: group.id,
          signals: { logs: true, metrics: false, traces: true },
        },
      ],
      totalCount: 1,
      pageNumber: 1,
      pageSize: 20,
    },
    hiddenUsers: false,
  })
  api.onlyFor(
    'GET',
    '/api/v1/audit-records/resource',
    (request) => request.query.get('resourceId') === first.id,
    () => ({ body: auditPage([]) }),
  )
  api.on('POST', root, (request) => {
    const created = destination({
      ...(request.body as object),
      id: 'otlp-new',
      delivery: unused,
      usedBy: { groupDefaults: 0, firstGroupIds: [], resources: 0, hiddenUsers: false },
    })
    api.json('GET', `${root}/otlp-new`, created)
    return { status: 201, body: created }
  })
  api.on('DELETE', `${root}/${first.id}`, () => {
    known = []
    return { status: 204 }
  })
}

test.beforeEach(async ({ page, signIn }) => {
  await page.clock.setSystemTime(now)
  await signIn(ada)
})

const openSecretDialog = async (page: Page) => {
  await page.getByRole('button', { name: 'New secret' }).click()
  return page.getByRole('dialog', { name: 'New secret' })
}

test.describe('every screen of telemetry fits desktop and phone', () => {
  const at = (section = '') => `/telemetry/otlp-main${section}`
  const screens: Record<
    string,
    { url: string; ready: string; open?: (page: Page) => Promise<unknown> }
  > = {
    list: { url: '/telemetry', ready: 'main-otlp' },
    creation: {
      url: '/telemetry/new',
      ready: 'What will be created',
      open: async (page) => {
        await page.getByRole('button', { name: 'Add header' }).click()
        await page.getByText('More settings').click()
      },
    },
    overview: { url: at(), ready: checkout.name },
    configuration: {
      url: at('/configuration'),
      ready: '2 changes',
      open: (page) => page.getByLabel('OTLP endpoint').fill('http://collector.example.net'),
    },
    activity: { url: at('/activity'), ready: 'main-otlp' },
    'new secret': {
      url: at('/configuration'),
      ready: 'nobody can read it back here',
      open: openSecretDialog,
    },
    'in use': {
      url: at(),
      ready: 'Choose another destination for these first',
      open: async (page) => {
        await page.getByRole('button', { name: 'More actions' }).click()
        await page.getByRole('menuitem', { name: 'Delete destination' }).click()
      },
    },
  }
  for (const theme of ['light', 'dark'] as const)
    for (const [name, screen] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        world(api)
        await page.goto(screen.url)
        await screen.open?.(page)
        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expect(
            page.getByRole('main').getByText(screen.ready).filter({ visible: true }).first(),
          ).toBeVisible()
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
        }
      })
})

test('a destination and its secret are created with the keyboard, without leaving the form', async ({
  page,
  api,
}) => {
  world(api)
  const main = page.getByRole('main')
  await page.goto('/telemetry/new')
  await main.getByLabel('Name', { exact: true }).focus()
  await page.keyboard.type('new-otlp')
  await main.getByLabel('OTLP endpoint').focus()
  await page.keyboard.type('https://otlp.example.net/otlp')
  await main.getByRole('button', { name: 'New secret' }).focus()
  await page.keyboard.press('Enter')
  const dialog = page.getByRole('dialog', { name: 'New secret' })
  await expect(dialog.getByLabel('Name', { exact: true })).toBeFocused()
  await page.keyboard.type('new-token')
  await dialog.getByLabel('Value', { exact: true }).focus()
  await page.keyboard.type('Bearer something')
  await page.keyboard.press('Enter')
  await expect(dialog).toBeHidden()
  await expect(main.getByLabel('Secret')).toBeFocused()
  await expect(main.getByLabel('Secret')).toHaveValue('secret-new')
  await expect(main.getByLabel('Key')).toHaveValue('authorization')
  await expect(main.getByRole('textbox', { name: 'Header' })).toHaveValue('Authorization')

  await main.getByRole('button', { name: 'Create destination' }).focus()
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL('/telemetry/otlp-new')
  await expect(main.getByText('Who should send data here?')).toBeVisible()
  const [{ body }] = api.requestsTo('POST', root)
  expect(body).toMatchObject({
    name: 'new-otlp',
    settings: {
      headers: [{ name: 'Authorization', value: { secretId: 'secret-new', key: 'authorization' } }],
    },
  })
})

test('Escape closes only the dialog, forgets the value and returns the focus', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto('/telemetry/otlp-main/configuration')
  const dialog = await openSecretDialog(page)
  await dialog.getByLabel('Value', { exact: true }).fill('Bearer something')
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  await expect(page.getByRole('button', { name: 'New secret' })).toBeFocused()
  await openSecretDialog(page)
  await expect(dialog.getByLabel('Value', { exact: true })).toHaveValue('')
})

test('Back under an open dialog closes it, so the page can still be used', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto('/telemetry/otlp-main')
  const sections = page.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Configuration' }).click()
  const dialog = await openSecretDialog(page)
  await dialog.getByLabel('Value', { exact: true }).fill('Bearer something')
  await page.goBack()
  await expect(page).toHaveURL('/telemetry/otlp-main')
  // A hidden modal dialog would take this click.
  await sections.getByRole('link', { name: 'Activity' }).click()
  await expect(page).toHaveURL('/telemetry/otlp-main/activity')
  await sections.getByRole('link', { name: 'Configuration' }).click()
  await expect(dialog).toBeHidden()
  await openSecretDialog(page)
  await expect(dialog.getByLabel('Value', { exact: true })).toHaveValue('')
})

test('a destination that nobody uses is deleted, and the list says so', async ({ page, api }) => {
  world(
    api,
    destination({
      delivery: unused,
      usedBy: { groupDefaults: 0, firstGroupIds: [], resources: 0, hiddenUsers: false },
    }),
  )
  await page.goto('/telemetry/otlp-main')
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Delete destination' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Delete destination' }).click()
  await expect(page).toHaveURL('/telemetry')
  await expect(page.getByText('main-otlp was deleted.')).toBeVisible()
  await expect(page.getByText('No destinations yet')).toBeVisible()
})
