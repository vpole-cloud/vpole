// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import {
  connectionsOf,
  databasePassword,
  network,
  postgresEndpoint,
  type Secret,
  type WrittenService,
} from './support/connections'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, desktop, mobile, useTheme } from './support/layout'
import {
  availableComputeProfile,
  availableStorageProfile,
  postgresCluster,
  resourceGroup,
  running,
  serviceWorkspace,
  webService,
} from './support/resources'
import { tenantSecret } from './support/secrets'
import { expectTenant, selectTenant } from './support/shell'
import {
  ada,
  alpha,
  beta,
  emptyOverview,
  groupMemberOf,
  memberOf,
  page as pageOf,
} from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

const group = resourceGroup('group-apps', { name: 'Applications' })
const base = webService('svc-checkout', group)
const orders = postgresCluster('pg-orders', group, { name: 'orders-db' })
const reports = postgresCluster('pg-reports', group, { name: 'reports-db' })
const ordersPassword = databasePassword('secret-orders', group, orders)
const reportsPassword = databasePassword('secret-reports', group, reports)
const payments = tenantSecret('secret-payments', group, {
  name: 'payments-key',
  keyNames: ['API_KEY'],
})
const fromNetwork = (
  connectionId: string,
  valueKind: 'Host' | 'Port' | 'Configuration',
  configurationKey?: string,
) => ({
  connectionId,
  /** The fake fills the name in, as the server does. */
  connection: null,
  valueKind,
  configurationKey: configurationKey ?? null,
})
/** The same as a write sends it. */
const byName = (
  connection: string,
  valueKind: 'Host' | 'Port' | 'Configuration',
  configurationKey?: string,
) => ({ connection, valueKind, configurationKey: configurationKey ?? null })
const checkout = {
  ...base,
  name: 'checkout',
  spec: {
    ...base.spec,
    config: {
      ...base.spec.config,
      environmentVariables: { LOG_LEVEL: 'info' },
      connectionEnvironmentReferences: {
        DB_HOST: fromNetwork('network-orders', 'Host'),
        DB_NAME: fromNetwork('network-orders', 'Configuration', 'database'),
      },
      secretEnvironmentReferences: {
        DB_PASSWORD: { secretId: ordersPassword.id, secret: null, key: 'password' },
        PAYMENTS_KEY: { secretId: payments.id, secret: null, key: 'API_KEY' },
      },
    },
  },
}
const passwordOnly = {
  ...checkout,
  spec: {
    ...checkout.spec,
    config: { ...checkout.spec.config, connectionEnvironmentReferences: {} },
  },
}
const toOrders = network('network-orders', checkout, { ...orders, group: group.id })
const list = `/web-services/${checkout.id}/connections`

const world = (
  api: FakePoleApi,
  {
    service = checkout as object,
    tenant = alpha,
    networks = [toOrders],
    bound = [ordersPassword.id, payments.id],
    secrets = [ordersPassword, reportsPassword, payments] as Secret[],
  } = {},
) => {
  memberOf(api, tenant)
  serviceWorkspace(api, group, [service as typeof checkout])
  return connectionsOf(api, group, service as typeof checkout, {
    databases: [orders, reports],
    secrets,
    networks,
    bound,
  })
}
const connected = (page: Page) => page.getByRole('list', { name: 'Connected resources' })
const row = (page: Page, name: string) =>
  connected(page)
    .getByRole('listitem')
    .filter({ has: page.getByRole('link', { name, exact: true }) })

const form = (page: Page, name = 'reports-db') =>
  page.getByRole('form', { name: `Connection to ${name}` })
const choose = (page: Page, name: string) => page.getByRole('radio', { name }).check()
const connections = '/api/v1/resource-connections'
const service = `/api/v1/web-services/${checkout.name}`
const bindings = (secret: Secret) => `/api/v1/secrets/${secret.name}/bindings`
const savedConfig = (api: FakePoleApi) =>
  api.requestsTo('PUT', service).map(({ body }) => (body as WrittenService).spec.config)

test('the list shows what the service uses, and each entry leads to its page', async ({
  page,
  api,
}) => {
  const waiting = { ...payments, missingValueKeys: ['API_KEY'] }
  world(api, {
    networks: [toOrders, network('network-reports', checkout, { ...reports, group: group.id })],
    secrets: [ordersPassword, waiting],
  })
  await page.goto(list)
  // A database and its password are one entry.
  await expect(
    connected(page)
      .getByRole('link', { name: /-db|-key/ })
      .and(page.locator('[href^="/"]:not(.button)')),
  ).toHaveText(['orders-db', 'payments-key', 'reports-db'])
  const database = row(page, 'orders-db')
  await expect(database).toContainText('PostgreSQL')
  await expect(database.getByText('Connected', { exact: true })).toBeVisible()
  await expect(database.getByRole('list', { name: 'Variables' }).getByRole('listitem')).toHaveText([
    'DB_HOST',
    'DB_NAME',
    'DB_PASSWORD',
  ])
  await expect(database).toContainText('orders-db.pole.svc:5432')
  await expect(database.getByRole('link', { name: 'orders-db', exact: true })).toHaveAttribute(
    'href',
    `/postgres/${orders.id}`,
  )
  await expect(row(page, 'payments-key')).toContainText('payments-key has keys without a value.')
  // Only an entry whose missing half matters asks for it.
  await expect(row(page, 'reports-db')).toContainText('Not complete')
  await expect(
    row(page, 'reports-db').getByRole('link', { name: 'Finish reports-db' }),
  ).toBeVisible()
  await expect(database.getByRole('link', { name: 'Edit orders-db' })).toBeVisible()
  await expect(page.getByText('this service', { exact: false })).toHaveCount(0)
})

for (const theme of ['light', 'dark'] as const)
  test(`both pages fit a phone and are readable, ${theme}`, async ({ page, api }) => {
    world(api)
    await useTheme(page, theme)
    await page.setViewportSize(mobile)
    await page.goto(list)
    await expect(row(page, 'orders-db')).toBeVisible()
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
    await page.goto(`${list}/new`)
    await choose(page, 'reports-db PostgreSQL')
    await expect(form(page).getByLabel('Host')).toBeVisible()
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })

test('a second database is connected with the keyboard: network, password and variables', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(list)
  await page.getByRole('link', { name: 'Connect a resource' }).press('Enter')
  await expect(page).toHaveURL(new RegExp(`${list}/new$`))
  await page.getByRole('radio', { name: 'reports-db PostgreSQL' }).press('Space')
  // DB_HOST belongs to the first database, so all names start with the name of this one.
  const host = form(page).getByLabel('Host')
  await expect(host).toHaveValue('REPORTS_DB_HOST')
  await form(page).getByLabel('Port').fill('')
  await host.fill('REPORTS_HOST')
  const summary = page.getByRole('region', { name: 'What will change' })
  await expect(summary).toContainText('checkout can reach reports-db on port 5432')
  await expect(summary).toContainText('checkout can read the password of reports-db')
  await expect(summary).toContainText('4 added')
  await host.press('Enter')

  await expect(page).toHaveURL(new RegExp(`${list}$`))
  await expect(page.getByText('reports-db is connected, and checkout rolls out now.')).toBeVisible()
  await expect(row(page, 'reports-db')).toContainText('Connecting')
  await expect(row(page, 'reports-db')).toContainText('REPORTS_HOST')
  const [created] = api.requestsTo('POST', connections)
  expect(created.body).toEqual({
    name: 'checkout-reports-db',
    source: { kind: 'WebService', name: 'checkout' },
    destination: { kind: 'PostgresCluster', name: 'reports-db' },
    endpoint: 'postgres',
  })
  expect(api.requestsTo('POST', bindings(reportsPassword)).map(({ body }) => body)).toEqual([
    {
      name: 'checkout-reports-db',
      consumer: { kind: 'WebService', name: 'checkout' },
      keyMappings: {},
    },
  ])
  const [config] = savedConfig(api)
  expect(config.connectionEnvironmentReferences).toEqual({
    DB_HOST: byName('checkout-orders-db', 'Host'),
    DB_NAME: byName('checkout-orders-db', 'Configuration', 'database'),
    REPORTS_HOST: byName('checkout-reports-db', 'Host'),
    REPORTS_DB_NAME: byName('checkout-reports-db', 'Configuration', 'database'),
  })
  expect(config.secretEnvironmentReferences).toEqual({
    DB_PASSWORD: { secret: ordersPassword.name, key: 'password' },
    PAYMENTS_KEY: { secret: payments.name, key: 'API_KEY' },
    REPORTS_DB_USER: { secret: reportsPassword.name, key: 'username' },
    REPORTS_DB_PASSWORD: { secret: reportsPassword.name, key: 'password' },
  })
  expect(config.environmentVariables).toEqual({ LOG_LEVEL: 'info' })
})

test('after a refusal the next press does only the rest', async ({ page, api }) => {
  world(api)
  api.on(
    'PUT',
    service,
    () => ({
      status: 412,
      body: { title: 'Changed', status: 412, code: 'web-services.revision-changed' },
    }),
    1,
  )
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  const connect = form(page).getByRole('button', { name: 'Connect', exact: true })
  await connect.click()
  await expect(form(page).getByRole('alert')).toContainText(
    'The service was changed at the same moment.',
  )
  await expect(form(page).getByRole('alert')).toContainText('The next press does only the rest.')
  await expect(form(page).getByLabel('Host')).toHaveValue('REPORTS_DB_HOST')
  await form(page).getByRole('button', { name: 'Save and roll out' }).click()
  await expect(row(page, 'reports-db')).toContainText('REPORTS_DB_HOST')
  expect(api.requestsTo('POST', connections)).toHaveLength(1)
  expect(api.requestsTo('POST', bindings(reportsPassword))).toHaveLength(1)
  expect(api.requestsTo('PUT', service)).toHaveLength(2)
})

test('a name that another connection has can be changed under More settings', async ({
  page,
  api,
}) => {
  world(api)
  api.on(
    'POST',
    connections,
    () => ({
      status: 409,
      body: { title: 'Taken', status: 409, code: 'resource-connections.name-exists' },
    }),
    1,
  )
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await expect(page.getByText('The connection is called checkout-reports-db.')).toBeVisible()
  await expect(page.getByText(/The access to the secret is called \S+\./)).toBeVisible()
  const connect = form(page).getByRole('button', { name: 'Connect', exact: true })
  await connect.click()
  const name = form(page).getByLabel('Name of the connection')
  await expect(name).toHaveAttribute('aria-invalid', 'true')
  await name.fill('checkout-reads-reports')
  await connect.click()
  await expect(row(page, 'reports-db')).toBeVisible()
  expect(api.requestsTo('POST', connections)[1].body).toMatchObject({
    name: 'checkout-reads-reports',
  })
})

test('a member cannot share the password of a database, and learns it before the press', async ({
  page,
  api,
}) => {
  world(api, { tenant: { ...alpha, role: 'Member' } })
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await expect(form(page)).toContainText(
    'Your access does not allow sharing the password of reports-db.',
  )
  await expect(form(page).getByLabel('Password')).toHaveCount(0)
  await form(page).getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'reports-db')).toContainText('REPORTS_DB_HOST')
  expect(api.requestsTo('POST', bindings(reportsPassword))).toHaveLength(0)
})

test('the variables of a connection can be renamed, removed and given a second name', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(list)
  await page.getByRole('link', { name: 'Edit orders-db' }).click()
  await expect(page).toHaveURL(new RegExp(`${list}/${orders.id}$`))
  const edit = form(page, 'orders-db')
  await expect(edit.getByLabel('Host')).toHaveValue('DB_HOST')
  // Values without a variable are offered, but nothing is added by itself.
  await expect(edit.getByLabel('Port')).toHaveValue('')
  await expect(edit.getByRole('button', { name: 'Save and roll out' })).toBeDisabled()
  await edit.getByLabel('Host').fill('LOG_LEVEL')
  await expect(edit).toContainText('The service has this variable in its configuration already.')
  await edit.getByLabel('Host').fill('DATABASE_HOST')
  await edit.getByLabel('Database').fill('')
  await edit.getByText('More settings').click()
  await edit.getByLabel('Give one value a second name').selectOption({ label: 'Password' })
  await edit.getByLabel('Password').nth(1).fill('PGPASSWORD')
  await edit.getByRole('button', { name: 'Save and roll out' }).click()
  await expect(row(page, 'orders-db')).toContainText('DATABASE_HOST')
  const [config] = savedConfig(api)
  expect(config.connectionEnvironmentReferences).toEqual({
    DATABASE_HOST: byName('checkout-orders-db', 'Host'),
  })
  expect(Object.keys(config.secretEnvironmentReferences).sort()).toEqual([
    'DB_PASSWORD',
    'PAYMENTS_KEY',
    'PGPASSWORD',
  ])
  expect(api.requestsTo('POST', connections)).toHaveLength(0)
})

test('"Disconnect" removes the variables first, and a refusal says what is left', async ({
  page,
  api,
}) => {
  world(api)
  api.on(
    'DELETE',
    `${connections}/${toOrders.name}`,
    () => ({
      status: 409,
      body: { title: 'Changed', status: 409, code: 'resource-connections.deletion-conflict' },
    }),
    1,
  )
  await page.goto(list)
  await page.getByRole('button', { name: 'Disconnect orders-db' }).click()
  const question = page.getByRole('dialog', { name: 'Disconnect orders-db?' })
  await expect(question).toContainText(
    'Running instances lose the access at once, before the new ones run.',
  )
  await expect(question.getByRole('listitem')).toHaveText(['DB_HOST', 'DB_NAME', 'DB_PASSWORD'])
  await question.getByRole('button', { name: 'Disconnect' }).click()
  await expect(question.getByRole('alert')).toContainText('The variables are removed already.')
  await question.getByRole('button', { name: 'Disconnect' }).click()
  await expect(page.getByText('orders-db is disconnected from checkout.')).toBeVisible()
  await expect(connected(page).getByRole('listitem').filter({ hasText: 'orders-db' })).toHaveCount(
    0,
  )
  expect(savedConfig(api)).toHaveLength(1)
  expect(savedConfig(api)[0]).toMatchObject({
    connectionEnvironmentReferences: {},
    secretEnvironmentReferences: { PAYMENTS_KEY: { secret: payments.name, key: 'API_KEY' } },
  })
  const removals = api.requestsTo('DELETE', /\/bindings\//)
  expect(removals.map(({ headers }) => headers['if-match'])).toEqual([
    expect.stringMatching(/^"[a-z-]+\.1"$/),
  ])
  const deletions = api.requestsTo('DELETE', new RegExp(connections))
  // Only the connection that the page read is removed.
  expect(deletions.map(({ headers }) => headers['if-match'])).toEqual([
    '"network-orders.1"',
    '"network-orders.1"',
  ])
})

test('the access of a service that Git owns can be cut, and its variables stay', async ({
  page,
  api,
}) => {
  world(api, {
    service: {
      ...checkout,
      gitOps: {
        sourceId: 'source',
        sourceUrl: 'https://github.com/example-org/declarations',
        blocker: null,
        pendingRemoval: false,
        configurationApplied: true,
      },
    },
  })
  await page.goto(list)
  await expect(page.getByRole('link', { name: 'Connect a resource' })).toHaveCount(0)
  await expect(page.getByRole('link', { name: 'Edit orders-db' })).toHaveCount(0)
  await page.getByRole('button', { name: 'Disconnect orders-db' }).click()
  const question = page.getByRole('dialog')
  await expect(question).toContainText('These variables stay, because Git manages the service.')
  await expect(question).toContainText(
    'Until they are removed in Git, Git cannot apply changes of this service',
  )
  await question.getByRole('button', { name: 'Disconnect' }).click()
  await expect(question).toHaveCount(0)
  const main = page.getByRole('main')
  await expect(main).toContainText(
    'These variables name a connection or a secret that is not there any more.',
  )
  await expect(main.getByText('DB_HOST')).toHaveCount(1)
  await expect(main.getByRole('button', { name: /Remove the variable/ })).toHaveCount(0)
  expect(savedConfig(api)).toEqual([])
})

test('a suspended connection says until when its resource can come back, and what its variables stop', async ({
  page,
  api,
}) => {
  const closed = toOrders.targets.map((target) => ({
    ...target,
    phase: 'Cleanup',
    status: 'Completed',
  }))
  world(api, {
    networks: [
      {
        ...toOrders,
        status: 'Suspended',
        suspension: {
          sourceRestorableUntilUtc: null,
          destinationRestorableUntilUtc: '2099-01-06T10:00:00Z',
        },
        targets: closed,
      },
    ],
  })
  await page.goto(list)
  await expect(row(page, 'orders-db')).toContainText('Suspended')
  await expect(row(page, 'orders-db')).toContainText(
    /when the resource is restored, until 6 January 2099/,
  )
  const main = page.getByRole('main')
  await expect(main).toContainText(
    'These variables use a suspended connection. Restore its resource to keep them. Until then, or until they are removed, vPole refuses new settings',
  )
  await expect(main).not.toContainText('that is not there any more')
  await expect(page.getByRole('button', { name: 'Disconnect orders-db' })).toBeVisible()
  const warning = (await main.locator('.ui-notice').boundingBox())!
  const connections = (await page.getByRole('list', { name: 'Connected resources' }).boundingBox())!
  expect(connections.y - (warning.y + warning.height)).toBeGreaterThanOrEqual(12)
  await expectFitsViewport(page)
  await page.setViewportSize(mobile)
  await expectFitsViewport(page)

  // The form of another resource names both ways out, not only the removal.
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await expect(form(page)).toContainText(
    'use a suspended connection. vPole refuses to change the service until its resource is restored, or until the variables are removed.',
  )
  await expect(form(page)).not.toContainText('that is not there any more')
  await expect(form(page).getByRole('button', { name: 'Connect', exact: true })).toBeDisabled()
  await form(page).getByRole('link', { name: 'Show the connections' }).click()
  await expect(row(page, 'orders-db')).toContainText('Suspended')
})

test('a removal names the variables that a restore would otherwise make work again', async ({
  page,
  api,
}) => {
  const { config } = checkout.spec
  const mixed = {
    ...checkout,
    spec: {
      ...checkout.spec,
      config: {
        ...config,
        connectionEnvironmentReferences: {
          ...config.connectionEnvironmentReferences,
          OLD_HOST: fromNetwork('network-gone', 'Host'),
        },
      },
    },
  }
  const suspension = {
    sourceRestorableUntilUtc: null,
    destinationRestorableUntilUtc: '2099-01-06T10:00:00Z',
  }
  world(api, { service: mixed, networks: [{ ...toOrders, status: 'Suspended', suspension }] })
  await page.goto(list)
  const warning =
    'DB_HOST, DB_NAME use a suspended connection. A restore of its resource opens the connection again, but does not bring these variables back.'

  // The server checks all variables together, so the removal of the missing one takes the others too.
  const missing = page.locator('.ui-notice').filter({ hasText: 'that is not there any more' })
  await missing.getByRole('button', { name: 'Remove the variable' }).click()
  const question = page.getByRole('dialog', { name: 'Remove the variables?' })
  for (const name of ['OLD_HOST', 'DB_HOST', 'DB_NAME'])
    await expect(question.getByRole('listitem').filter({ hasText: name })).toBeVisible()
  await expect(question).toContainText(warning)
  await page.setViewportSize(mobile)
  await expectFitsViewport(page)
  await page.setViewportSize(desktop)
  await question.getByRole('button', { name: 'Cancel' }).click()

  await page.getByRole('button', { name: 'Disconnect payments-key' }).click()
  await expect(page.getByRole('dialog')).toContainText(warning)
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()

  await missing.getByRole('button', { name: 'Remove the variable' }).click()
  await question.getByRole('button', { name: 'Remove variables' }).click()
  await expect(question).toHaveCount(0)
  expect(savedConfig(api)[0].connectionEnvironmentReferences).toEqual({})
})

test('the question about disconnecting ends also when the list hears of the deletion first', async ({
  page,
  api,
  realtime,
}) => {
  const state = world(api)
  await realtime.enable()
  await page.goto(list)
  await page.getByRole('button', { name: 'Disconnect orders-db' }).click()
  // The answer to the last read comes after the list shows the connection as being removed.
  api.on('GET', service, () => ({ body: state.service, delayMs: 1500 }))
  api.on('GET', connections, (request) => ({ body: pageOf(request, state.networks) }))
  await page.getByRole('dialog').getByRole('button', { name: 'Disconnect' }).click()
  await expect
    .poll(() => api.requestsTo('DELETE', `${connections}/checkout-orders-db`))
    .toHaveLength(1)
  await realtime.change({ topic: 'resource-connections', tenantId: alpha.id })
  await expect(row(page, 'orders-db')).toContainText('Disconnecting')
  await expect(page.getByText('orders-db is disconnected from checkout.')).toBeVisible()
  await expect(page.getByRole('dialog')).toHaveCount(0)
})

test('the form stays while it saves, also when the new password is read before the new connection', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await form(page).getByLabel('Host').fill('REPORTS_HOST')
  api.on('GET', connections, (request) => ({
    body: pageOf(request, state.networks),
    delayMs: state.bound.includes(reportsPassword.id) ? 1000 : 0,
  }))
  api.on(
    'PUT',
    service,
    () => ({ status: 503, body: { title: 'The service is not available', status: 503 } }),
    1,
  )
  await form(page).getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(form(page)).toContainText('The next press does only the rest.')
  await expect(form(page).getByLabel('Host')).toHaveValue('REPORTS_HOST')
  await form(page).getByRole('button', { name: 'Save and roll out' }).click()
  await expect(row(page, 'reports-db')).toContainText('REPORTS_HOST')
  expect(api.requestsTo('POST', connections)).toHaveLength(1)
})

test('a connection is finished also when the reader looks at the list meanwhile', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(list)
  await page.getByRole('link', { name: 'Connect a resource' }).click()
  await choose(page, 'reports-db PostgreSQL')
  api.on('POST', bindings(reportsPassword), async () => {
    state.bound.push(reportsPassword.id)
    return { status: 200, body: { id: reportsPassword.id, revision: 2 }, delayMs: 1500 }
  })
  await form(page).getByRole('button', { name: 'Connect', exact: true }).click()
  await expect.poll(() => api.requestsTo('POST', bindings(reportsPassword))).toHaveLength(1)
  await page.goBack()
  await expect(page.getByRole('main')).toContainText('A connection is being saved.')
  await expect(page.getByRole('button', { name: 'Discard them' })).toHaveCount(0)
  await expect(row(page, 'reports-db')).toContainText('REPORTS_DB_PASSWORD')
  await expect(page.getByText('A connection is being saved.')).toHaveCount(0)
  await expect(page).toHaveURL(new RegExp(`${list}$`))
})

test.describe('a page that is left while it connects', () => {
  /** Presses "Connect" and stops the server at the second of the three commands. */
  const connecting = async (page: Page, api: FakePoleApi, tenants = [alpha]) => {
    const state = world(api)
    memberOf(api, ...tenants)
    let answer = () => {}
    const answered = new Promise<void>((resolve) => (answer = resolve))
    api.on('POST', bindings(reportsPassword), async () => {
      state.bound.push(reportsPassword.id)
      await answered
      return { status: 200, body: { id: reportsPassword.id, revision: 2 } }
    })
    await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
    await form(page).getByRole('button', { name: 'Connect', exact: true }).click()
    await expect.poll(() => api.requestsTo('POST', bindings(reportsPassword))).toHaveLength(1)
    return answer
  }
  const sections = (page: Page) => page.getByTestId('section-links')
  const discard = (page: Page) => page.getByRole('dialog', { name: 'Discard unsaved changes?' })

  test('another section: it finishes and leaves the reader there', async ({ page, api }) => {
    const answer = await connecting(page, api)
    await sections(page).getByRole('link', { name: 'Activity' }).click()
    await expect(page).toHaveURL(`/web-services/${checkout.id}/activity`)
    answer()
    await expect(
      page.getByText('reports-db is connected, and checkout rolls out now.'),
    ).toBeVisible()
    await expect(page).toHaveURL(`/web-services/${checkout.id}/activity`)
    await expect(sections(page)).not.toContainText('unsaved changes')
    await sections(page).getByRole('link', { name: 'Connections' }).click()
    await expect(row(page, 'reports-db')).toContainText('REPORTS_DB_PASSWORD')
    await expect(form(page)).toBeHidden()
  })

  test('another page: it asks first, and the way back shows what was done', async ({
    page,
    api,
  }) => {
    const answer = await connecting(page, api)
    const menu = page.getByRole('navigation', { name: 'Primary' })
    await menu.getByRole('link', { name: 'Web services' }).click()
    await discard(page).getByRole('button', { name: 'Cancel' }).click()
    await expect(form(page).getByRole('button', { name: 'Connecting…' })).toBeVisible()
    await menu.getByRole('link', { name: 'Web services' }).click()
    await discard(page).getByRole('button', { name: 'Discard and continue' }).click()
    await expect(page).toHaveURL('/web-services')
    answer()
    await page.getByRole('link', { name: 'checkout', exact: true }).click()
    await sections(page).getByRole('link', { name: 'Connections' }).click()
    await expect(row(page, 'reports-db')).toContainText('No variables use it.')
    expect(savedConfig(api)).toEqual([])
    await page.getByRole('link', { name: 'Edit reports-db' }).click()
    await form(page).getByLabel('Host').fill('REPORTS_HOST')
    await form(page).getByRole('button', { name: 'Save and roll out' }).click()
    await expect(row(page, 'reports-db')).toContainText('REPORTS_HOST')
    expect(api.requestsTo('POST', connections)).toHaveLength(1)
  })

  test('another tenant: it asks first, and nothing more is sent', async ({ page, api }) => {
    emptyOverview(api)
    const answer = await connecting(page, api, [alpha, beta])
    await selectTenant(page, beta.id)
    await discard(page).getByRole('button', { name: 'Discard and continue' }).click()
    await expectTenant(page, beta.id)
    answer()
    await expect(page).toHaveURL('/web-services')
    await selectTenant(page, alpha.id)
    await expectTenant(page, alpha.id)
    await expect(discard(page)).toHaveCount(0)
    expect(savedConfig(api)).toEqual([])
  })

  test('the permission goes away: nothing more is sent, and nothing waits', async ({
    page,
    api,
    realtime,
  }) => {
    await realtime.enable()
    const answer = await connecting(page, api)
    memberOf(api, { ...alpha, role: 'Viewer' })
    await realtime.change({ topic: 'tenant-access', resourceId: ada.subject })
    const main = page.getByRole('main')
    await expect(main).toContainText('Your access does not allow changing the connections')
    answer()
    await expect(sections(page)).not.toContainText('unsaved changes')
    await main.getByRole('link', { name: 'All connections' }).click()
    await expect(row(page, 'reports-db')).toBeVisible()
    await expect(main).not.toContainText('is being saved')
    expect(savedConfig(api)).toEqual([])
  })
})

test('a refused connection keeps its form and its reason for a reader who looks at the list', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(list)
  await page.getByRole('link', { name: 'Connect a resource' }).click()
  await choose(page, 'reports-db PostgreSQL')
  api.on(
    'PUT',
    service,
    () => ({
      status: 412,
      body: { title: 'Changed', status: 412, code: 'web-services.revision-changed' },
      delayMs: 1500,
    }),
    1,
  )
  await form(page).getByRole('button', { name: 'Connect', exact: true }).click()
  await expect.poll(() => api.requestsTo('PUT', service)).toHaveLength(1)
  // Another choice would stop the command halfway.
  await expect(page.getByRole('radio', { name: /^orders-db / })).toBeDisabled()
  await page.goBack()
  const main = page.getByRole('main')
  await expect(main).toContainText('A connection has changes that are not saved.')
  await main.getByRole('link', { name: 'Continue with it' }).click()
  await expect(form(page)).toContainText('The service was changed at the same moment. Try again.')
  await form(page).getByRole('button', { name: 'Save and roll out' }).click()
  await expect(row(page, 'reports-db')).toContainText('REPORTS_DB_HOST')
})

test('disconnecting changes no variable that the question does not name', async ({ page, api }) => {
  const unused = {
    ...checkout,
    spec: {
      ...checkout.spec,
      config: {
        ...checkout.spec.config,
        connectionEnvironmentReferences: { OLD_HOST: fromNetwork('network-gone', 'Host') },
        secretEnvironmentReferences: {},
      },
    },
  }
  world(api, { service: unused, networks: [], bound: [payments.id] })
  await page.goto(list)
  await expect(page.getByRole('main')).toContainText('OLD_HOST')
  await page.getByRole('button', { name: 'Disconnect payments-key' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Disconnect' }).click()
  await expect(page.getByText('payments-key is disconnected from checkout.')).toBeVisible()
  expect(savedConfig(api)).toEqual([])
})

test('the question about disconnecting is asked again when somebody added a variable', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(list)
  await page.getByRole('button', { name: 'Disconnect orders-db' }).click()
  const question = page.getByRole('dialog')
  await expect(question).toContainText('DB_HOST')
  const { config } = checkout.spec
  state.service = {
    ...checkout,
    activeRevision: checkout.activeRevision + 1,
    spec: {
      ...checkout.spec,
      config: {
        ...config,
        connectionEnvironmentReferences: {
          ...config.connectionEnvironmentReferences,
          DB_PORT: fromNetwork('network-orders', 'Port'),
        },
      },
    },
  }
  await question.getByRole('button', { name: 'Disconnect' }).click()
  await expect(question).toContainText('The question names the current ones now.')
  await expect(question.getByRole('listitem').filter({ hasText: 'DB_PORT' })).toBeVisible()
  expect(savedConfig(api)).toEqual([])
  expect(api.requestsTo('DELETE', new RegExp(connections))).toHaveLength(0)
  await question.getByRole('button', { name: 'Disconnect' }).click()
  await expect(question).toHaveCount(0)
  expect(savedConfig(api)[0].connectionEnvironmentReferences).toEqual({})
})

test('variables that somebody else changed are shown again before they are saved', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(`${list}/${orders.id}`)
  const edit = form(page, 'orders-db')
  await edit.getByLabel('Host').fill('MY_HOST')
  state.service = {
    ...checkout,
    activeRevision: checkout.activeRevision + 1,
    spec: {
      ...checkout.spec,
      config: {
        ...checkout.spec.config,
        connectionEnvironmentReferences: { THEIR_HOST: fromNetwork('network-orders', 'Host') },
      },
    },
  }
  await edit.getByRole('button', { name: 'Save and roll out' }).click()
  await expect(edit).toContainText('Somebody changed the variables of this connection')
  await expect(edit.getByLabel('Host')).toHaveValue('THEIR_HOST')
  expect(savedConfig(api)).toEqual([])
})

test('a member of selected groups can remove a gone connection and a gone secret together', async ({
  page,
  api,
}) => {
  world(api, { networks: [], bound: [payments.id] })
  groupMemberOf(api, alpha, { [group.id]: 'Admin' })
  await page.goto(list)
  const main = page.getByRole('main')
  await expect(main).toContainText('or you may not see it')
  const remove = main.getByRole('button', { name: /^Remove the variable/ })
  await expect(remove).toHaveCount(2)
  const question = page.getByRole('dialog')
  // The server checks all variables together, so the certain one alone is refused.
  await remove.first().click()
  await question.getByRole('button', { name: /^Remove/ }).click()
  await expect(question).toContainText('DB_HOST, DB_NAME can be the reason.')
  await question.getByRole('button', { name: 'Cancel' }).click()
  await remove.last().click()
  await expect(question.getByRole('listitem')).toHaveText(['DB_PASSWORD', 'DB_HOST', 'DB_NAME'])
  await question.getByRole('button', { name: 'Remove variables' }).click()
  await expect(question).toHaveCount(0)
  await expect(remove).toHaveCount(0)
})

test('a further endpoint of a connected resource is connected too', async ({ page, api }) => {
  memberOf(api, alpha)
  serviceWorkspace(api, group, [checkout])
  const metrics = { ...postgresEndpoint, id: 'metrics', displayName: 'Metrics', port: 9187 }
  connectionsOf(api, group, checkout, {
    databases: [{ ...orders, endpoints: [postgresEndpoint, metrics] }],
    secrets: [ordersPassword, payments],
    networks: [toOrders],
    bound: [ordersPassword.id, payments.id],
  })
  await page.goto(`${list}/${orders.id}`)
  const edit = form(page, 'orders-db')
  await expect(edit.getByLabel('Endpoint').locator('option:checked')).toContainText('(connected)')
  await edit.getByLabel('Endpoint').selectOption('metrics')
  await expect(edit).toContainText('checkout can reach orders-db on port 9187')
  await expect(edit.getByLabel('Host of PostgreSQL read/write')).toHaveValue('DB_HOST')
  await edit.getByLabel('Host', { exact: true }).fill('METRICS_HOST')
  await edit.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'orders-db')).toContainText('METRICS_HOST')
  expect(api.requestsTo('POST', connections)[0].body).toMatchObject({
    name: 'checkout-orders-db-metrics',
    endpoint: 'metrics',
  })
  expect(savedConfig(api)[0].connectionEnvironmentReferences).toMatchObject({
    DB_HOST: { connection: 'checkout-orders-db' },
    METRICS_HOST: { connection: 'checkout-orders-db-metrics' },
  })
  // Both belong to one entry, so the question names everything that closes.
  await page.getByRole('button', { name: 'Disconnect orders-db' }).click()
  const question = page.getByRole('dialog')
  await expect(question).toContainText('All of these connections close:')
  await expect(question.getByRole('listitem').filter({ hasText: 'checkout-' })).toHaveText([
    'checkout-orders-db: postgres, port 5432',
    'checkout-orders-db-metrics: metrics, port 9187',
  ])
  await question.getByRole('button', { name: 'Disconnect' }).click()
  await expect(row(page, 'orders-db')).toHaveCount(0)
  expect(api.requestsTo('DELETE', new RegExp(connections))).toHaveLength(2)
})

for (const [what, answer] of [
  [
    'a refusal',
    {
      status: 409,
      body: { status: 409, title: 'Taken', code: 'resource-connections.name-exists' },
    },
  ],
  ['no answer', { status: 502, body: {} }],
] as const)
  test(`another endpoint after ${what} does not look connected by the failed request`, async ({
    page,
    api,
  }) => {
    memberOf(api, alpha)
    serviceWorkspace(api, group, [checkout])
    const metrics = { ...postgresEndpoint, id: 'metrics', displayName: 'Metrics', port: 9187 }
    connectionsOf(api, group, checkout, {
      databases: [{ ...orders, endpoints: [postgresEndpoint, metrics] }],
      secrets: [ordersPassword, payments],
      networks: [toOrders],
      bound: [ordersPassword.id, payments.id],
    })
    api.on('POST', connections, () => answer)
    await page.goto(`${list}/${orders.id}`)
    const edit = form(page, 'orders-db')
    await edit.getByLabel('Endpoint').selectOption('metrics')
    await edit.getByRole('button', { name: 'Connect', exact: true }).click()
    await expect(edit.getByRole('alert')).toBeVisible()
    await edit.getByLabel('Endpoint').selectOption(postgresEndpoint.id)
    await expect(edit).toContainText('Nothing yet')
    await expect(edit).not.toContainText('saved already')
    await expect(edit.getByRole('alert')).toHaveCount(0)
  })

test('access to a resource of a group without the permission is not removed here', async ({
  page,
  api,
}) => {
  const elsewhere = network('network-orders', checkout, { ...orders, group: 'group-data' })
  world(api, { networks: [elsewhere], bound: [payments.id] })
  groupMemberOf(api, alpha, { [group.id]: 'Admin', 'group-data': 'Viewer' })
  await page.goto(list)
  await expect(row(page, 'orders-db')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Disconnect orders-db' })).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Disconnect payments-key' })).toBeVisible()
})

test('a secret that only its resource may use, or of another scope, is not offered', async ({
  page,
  api,
}) => {
  const owned = {
    ...reportsPassword,
    managedBy: {
      resourceType: 'pole/postgresql',
      resourceId: reports.id,
      bindingId: 'owner',
      purpose: 'ApplicationCredentials',
      sharingPolicy: 'OwnerOnly',
    },
  }
  const isolated = {
    ...payments,
    id: 'secret-isolated',
    name: 'isolated-key',
    isolationScopeId: 'scope-2',
  }
  world(api, { secrets: [ordersPassword, owned, payments, isolated] })
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await expect(form(page).getByLabel('Host')).toBeVisible()
  await expect(form(page).getByLabel('Password')).toHaveCount(0)
  await choose(page, 'reports-db-app Secret')
  await expect(page.getByRole('main')).toContainText(
    'Only the resource that manages reports-db-app can use it.',
  )
  await choose(page, 'isolated-key Secret')
  await expect(form(page, 'isolated-key')).toContainText(
    'A service can use only the secrets of its own group and isolation scope.',
  )
  await expect(
    form(page, 'isolated-key').getByRole('button', { name: 'Connect', exact: true }),
  ).toBeDisabled()
})

test('a database of another scope is connected without its password', async ({ page, api }) => {
  world(api, { secrets: [{ ...reportsPassword, isolationScopeId: 'scope-2' }], bound: [] })
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await expect(form(page)).toContainText(
    'The password of reports-db works only inside its own group and isolation scope, so the service gets the address alone.',
  )
  await expect(form(page).getByLabel('Password')).toHaveCount(0)
})

test('two resources with long names are connected without naming the connections', async ({
  page,
  api,
}) => {
  const long = { ...base, name: 'payments-gateway-of-the-region' }
  const databases = [
    { ...orders, name: 'orders-database-of-the-shop-eu' },
    { ...reports, name: 'orders-database-of-the-shop-us' },
  ]
  memberOf(api, alpha)
  serviceWorkspace(api, group, [long])
  connectionsOf(api, group, long, { databases })
  for (const { id, name } of databases) {
    await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${id}`)
    await form(page, name).getByRole('button', { name: 'Connect', exact: true }).click()
    await expect(row(page, name)).toBeVisible()
  }
  const names = api
    .requestsTo('POST', connections)
    .map(({ body }) => (body as { name: string }).name)
  expect(new Set(names).size).toBe(2)
  expect(names.filter((name) => name.length > 30)).toEqual([])
})

test('a password without network access is finished under the name of its database', async ({
  page,
  api,
}) => {
  world(api, { networks: [], bound: [ordersPassword.id, payments.id], service: passwordOnly })
  await page.goto(list)
  const database = row(page, 'orders-db')
  await expect(database).toContainText('Not complete')
  await expect(database).toContainText('DB_PASSWORD')
  await database.getByRole('link', { name: 'Finish orders-db' }).click()
  await expect(form(page, 'orders-db')).toContainText('checkout can reach orders-db on port 5432')
  await form(page, 'orders-db').getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(page.getByText('orders-db is connected to checkout.')).toBeVisible()
  expect(
    api.requestsTo('POST', '/api/v1/resource-connections').map(({ body }) => body),
  ).toMatchObject([{ destination: { kind: 'PostgresCluster', name: 'orders-db' } }])
  // The variables did not change, so nothing rolls out.
  expect(savedConfig(api)).toEqual([])
})

test('a reader sees the connections and no action', async ({ page, api }) => {
  world(api, { tenant: { ...alpha, role: 'Viewer' } })
  await page.goto(list)
  await expect(row(page, 'orders-db')).toBeVisible()
  await expect(connected(page).getByRole('button')).toHaveCount(0)
  await expect(page.getByRole('link', { name: /^(Edit|Finish|Connect a)/ })).toHaveCount(0)
  await page.goto(`${list}/new`)
  await expect(page.getByRole('main')).toContainText(
    'Your access does not allow changing the connections of this service.',
  )
})

test('a service without ports says that nothing can reach it, and offers no connection', async ({
  page,
  api,
}) => {
  world(api, { networks: [], bound: [], service: base })
  const worker = { ...webService('svc-worker', group), name: 'mail-worker' }
  running(api, 'pole/web-service', worker, group.id, [worker.placement])
  await page.goto(
    `/web-services/${base.id}/connections/new?type=pole%2Fweb-service&resource=${worker.id}`,
  )
  const fields = form(page, worker.name)
  await expect(fields).toContainText('mail-worker has no port that another resource can reach.')
  await expect(fields.getByRole('button', { name: 'Connect', exact: true })).toBeDisabled()
  await expect(fields.getByRole('button', { name: 'Cancel' })).toBeEnabled()
})

test('variables of a connection that is gone are removed before anything else', async ({
  page,
  api,
}) => {
  world(api, { networks: [], bound: [payments.id] })
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await expect(form(page)).toContainText('DB_HOST, DB_NAME, DB_PASSWORD name something')
  await expect(form(page).getByRole('button', { name: 'Connect', exact: true })).toBeDisabled()
  await form(page).getByRole('link', { name: 'Remove them first' }).click()
  await expect(page.getByRole('main')).toContainText(
    'vPole refuses new settings and “Deploy again”',
  )
  await page.getByRole('button', { name: 'Remove the variables' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Remove variables' }).click()
  await expect(page.getByRole('button', { name: 'Remove the variables' })).toHaveCount(0)
  expect(savedConfig(api)[0]).toMatchObject({
    connectionEnvironmentReferences: {},
    secretEnvironmentReferences: { PAYMENTS_KEY: { secret: payments.name, key: 'API_KEY' } },
  })
})

test('a member of one group learns that a connection can be hidden, and can connect others', async ({
  page,
  api,
}) => {
  world(api, { networks: [], bound: [ordersPassword.id, payments.id] })
  groupMemberOf(api, alpha, { [group.id]: 'Admin' })
  await page.goto(list)
  await expect(page.getByRole('main')).toContainText(
    'The connection of these variables does not exist any more, or you may not see it.',
  )
  await page.goto(`${list}/${reports.id}`)
  await expect(page.getByRole('main')).toContainText(
    'This connection does not exist any more, or you may not see it.',
  )
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await expect(form(page).getByRole('button', { name: 'Connect', exact: true })).toBeEnabled()
})

test('typed names survive a look at the list and at another section', async ({ page, api }) => {
  world(api)
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await form(page).getByLabel('Host').fill('REPORTS_HOST')
  const sections = page.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Overview' }).click()
  await expect(sections.getByRole('link', { name: /Connections/ })).toContainText('unsaved changes')
  await sections.getByRole('link', { name: /Connections/ }).click()
  await expect(row(page, 'orders-db')).toBeVisible()
  await page.getByRole('link', { name: 'Continue with it' }).click()
  await expect(form(page).getByLabel('Host')).toHaveValue('REPORTS_HOST')
  await sections.getByRole('link', { name: /Connections/ }).click()
  await page.getByRole('button', { name: 'Discard them' }).click()
  await expect(sections).not.toContainText('unsaved changes')
  await page.getByRole('link', { name: 'Connect a resource' }).click()
  await expect(form(page)).toHaveCount(0)
})

test('"Connect" saves from the saved service, and a draft of the settings stays', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(`/web-services/${checkout.id}/configuration`)
  const level = page.getByRole('textbox', { name: 'Value of LOG_LEVEL' })
  await level.fill('debug')
  const sections = page.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Connections' }).click()
  await page.getByRole('link', { name: 'Connect a resource' }).click()
  await choose(page, 'reports-db PostgreSQL')
  await form(page).getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'reports-db')).toBeVisible()
  expect(savedConfig(api)[0].environmentVariables).toEqual({ LOG_LEVEL: 'info' })
  await sections.getByRole('link', { name: /Configuration/ }).click()
  await expect(level).toHaveValue('debug')
  await page.getByRole('button', { name: 'Save and roll out' }).click()
  await expect.poll(() => savedConfig(api).length).toBe(2)
  expect(savedConfig(api)[1].environmentVariables).toEqual({ LOG_LEVEL: 'debug' })
  expect(Object.keys(savedConfig(api)[1].connectionEnvironmentReferences)).toContain(
    'REPORTS_DB_HOST',
  )
})

test('a draft with the name of a new variable says that a connection sets it now', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(`/web-services/${checkout.id}/configuration`)
  await page.getByRole('button', { name: 'Add variable' }).click()
  await page.getByLabel('Name of the new variable').fill('REPORTS_DB_HOST')
  await page.getByLabel('Value of REPORTS_DB_HOST').fill('elsewhere')
  const sections = page.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Connections' }).click()
  await page.getByRole('link', { name: 'Connect a resource' }).click()
  await choose(page, 'reports-db PostgreSQL')
  await form(page).getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'reports-db')).toBeVisible()
  await sections.getByRole('link', { name: /Configuration/ }).click()
  await expect(page.getByLabel('Value of REPORTS_DB_HOST')).toHaveValue('elsewhere')
  await expect(page.getByText('A connection or a secret already sets this variable.')).toBeVisible()
})

test('settings that a broken variable keeps from being saved name it and lead to Connections', async ({
  page,
  api,
}) => {
  world(api, { networks: [] })
  await page.goto(`/web-services/${checkout.id}/configuration`)
  await page.getByRole('textbox', { name: 'Value of LOG_LEVEL' }).fill('debug')
  await page.getByRole('button', { name: 'Save and roll out' }).click()
  const refusal = page.getByRole('alert')
  await expect(refusal).toContainText('Refused: DB_HOST, DB_NAME name a connection or a secret')
  await refusal.getByRole('link', { name: 'Open Connections' }).click()
  await expect(page.getByRole('button', { name: 'Remove the variables' })).toBeVisible()
})

test('resources are found by name and kind, and the password of a database leads to it', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(`${list}/new`)
  const names = page.getByRole('radiogroup', { name: 'Resource' }).getByRole('radio')
  await expect(names).toHaveCount(5)
  await expect(page.getByText('The password of orders-db.')).toBeVisible()
  await page.getByLabel('Kind').selectOption('Secret')
  await expect(names).toHaveCount(3)
  await page.getByLabel('Find by name').fill('REPORTS')
  await expect(names).toHaveCount(1)
  await choose(page, 'reports-db-app Secret')
  await expect(page.getByText('reports-db-app belongs to another resource.')).toBeVisible()
  await page.getByRole('button', { name: 'Connect that resource' }).click()
  await expect(form(page).getByLabel('Host')).toHaveValue('REPORTS_DB_HOST')
  await page.getByLabel('Find by name').fill('nothing')
  await expect(page.getByText('Nothing here matches.')).toBeVisible()
})

test('a new database can be created on the way, and comes back chosen', async ({ page, api }) => {
  world(api)
  api.on('POST', '/api/v1/postgres', () => ({
    status: 202,
    body: { id: reports.id, placement: reports.placement },
  }))
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  await page.goto(`${list}/new`)
  await page.getByRole('link', { name: 'Create a new database' }).click()
  await expect(page.getByRole('heading', { name: 'New database' })).toBeVisible()
  await expect(
    page.getByText('After that you connect the web service to this database.'),
  ).toBeVisible()
  await expect(page.getByRole('link', { name: 'Cancel' })).toHaveAttribute('href', `${list}/new`)
  await page.getByLabel('Name', { exact: true }).fill('reports-db')
  await page.getByRole('button', { name: 'Create database' }).click()
  await expect(form(page)).toBeVisible()
  await expect(page.getByRole('radio', { name: 'reports-db PostgreSQL' })).toBeChecked()
  // Back leads to the list and not to a form that would create the database again.
  await expect(page).toHaveURL(
    `${list}/new?type=${encodeURIComponent('pole/postgresql')}&resource=${reports.id}`,
  )
})

test('a Secret gives its keys as variables without a network connection', async ({ page, api }) => {
  world(api, { service: base, networks: [], bound: [] })
  await page.goto(`${list}/new`)
  await choose(page, 'payments-key Secret')
  const key = form(page, 'payments-key')
  await expect(key.getByLabel('API_KEY')).toHaveValue('API_KEY')
  await key.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'payments-key')).toContainText('API_KEY')
  expect(api.requestsTo('POST', connections)).toHaveLength(0)
  expect(api.requestsTo('POST', bindings(payments))).toHaveLength(1)
})

test('the access to a Secret gets another name when somebody has the proposed one', async ({
  page,
  api,
}) => {
  const state = world(api, { service: base, networks: [], bound: [] })
  api.problem('POST', bindings(payments), 409, {
    code: 'secrets.binding-name-taken',
    detail: 'Another binding has this name.',
  })
  await page.goto(`${list}/new`)
  await choose(page, 'payments-key Secret')
  const key = form(page, 'payments-key')
  await expect(key).toContainText('The access to the secret is called svc-checkout-payments-key.')
  await key.getByRole('button', { name: 'Connect', exact: true }).click()
  const name = key.getByLabel('Name of the access to the secret')
  await expect(name).toHaveAttribute('aria-invalid', 'true')
  await expect(key).toContainText('Another access has this name.')

  api.on('POST', bindings(payments), () => {
    state.bound.push(payments.id)
    return { status: 200, body: { id: payments.id, revision: 2 } }
  })
  await name.fill('checkout-payments')
  await key.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'payments-key')).toContainText('API_KEY')
  expect(
    api.requestsTo('POST', bindings(payments)).map(({ body }) => (body as { name: string }).name),
  ).toEqual(['svc-checkout-payments-key', 'checkout-payments'])
})

test.describe('Back while the question about disconnecting is open', () => {
  const section = (page: Page, name: string) =>
    page.getByTestId('section-links').getByRole('link', { name })
  const question = (page: Page) => page.getByRole('dialog', { name: 'Disconnect orders-db?' })
  const ask = async (page: Page) => {
    await page.goto(`/web-services/${checkout.id}`)
    await section(page, 'Connections').click()
    await page.getByRole('button', { name: 'Disconnect orders-db' }).click()
    await expect(question(page)).toBeVisible()
  }
  /** Presses "Disconnect", leaves before the deletion is answered, and gives that answer when it is called. */
  const leaveWhileItRuns = async (page: Page, api: FakePoleApi, refuse: boolean) => {
    let answer = () => {}
    const held = new Promise<void>((resolve) => (answer = resolve))
    const status = refuse ? 409 : 202
    api.on(
      'DELETE',
      `${connections}/${toOrders.name}`,
      async () => {
        await held
        return refuse
          ? {
              status,
              body: { title: 'Changed', status, code: 'resource-connections.deletion-conflict' },
            }
          : { status, body: { id: toOrders.id, status: 'Deleting', generation: 2 } }
      },
      1,
    )
    await ask(page)
    await question(page).getByRole('button', { name: 'Disconnect' }).click()
    await expect.poll(() => api.requestsTo('DELETE', new RegExp(connections))).toHaveLength(1)
    await page.goBack()
    await section(page, 'Activity').click()
    await expect(page).toHaveURL(`/web-services/${checkout.id}/activity`)
    return answer
  }

  test('nothing is sent, and the question is gone', async ({ page, api }) => {
    world(api)
    await ask(page)
    await page.goBack()
    await section(page, 'Activity').click()
    await expect(page).toHaveURL(`/web-services/${checkout.id}/activity`)
    await section(page, 'Connections').click()
    await expect(row(page, 'orders-db')).toBeVisible()
    await expect(question(page)).toHaveCount(0)
    expect(savedConfig(api)).toHaveLength(0)
    expect(api.requestsTo('DELETE', /./)).toHaveLength(0)
  })

  test('a request that is accepted later says so where the reader is', async ({ page, api }) => {
    world(api)
    const answer = await leaveWhileItRuns(page, api, false)
    await expect(page.getByText('orders-db is disconnected from checkout.')).toHaveCount(0)
    answer()
    await expect(page.getByText('orders-db is disconnected from checkout.')).toBeVisible()
    await expect(page).toHaveURL(`/web-services/${checkout.id}/activity`)
    await expect(section(page, 'Activity')).toBeFocused()
    await section(page, 'Connections').click()
    await expect(page.getByRole('heading', { name: 'Connections' })).toBeVisible()
    await expect(question(page)).toHaveCount(0)
    expect(api.requestsTo('DELETE', new RegExp(connections))).toHaveLength(1)
  })

  test('a request that is refused later says why when the reader returns', async ({
    page,
    api,
  }) => {
    world(api)
    const answer = await leaveWhileItRuns(page, api, true)
    const refusal = page.waitForResponse((response) => response.status() === 409)
    answer()
    await refusal
    await expect(section(page, 'Activity')).toBeFocused()
    await section(page, 'Connections').click()
    await expect(question(page).getByRole('alert')).toContainText('Try again.')
    expect(api.requestsTo('DELETE', new RegExp(connections))).toHaveLength(1)
    await question(page).getByRole('button', { name: 'Cancel' }).click()
    await expect(question(page)).toHaveCount(0)
    await expect(page.getByRole('button', { name: 'Disconnect orders-db' })).toBeFocused()
  })
})
