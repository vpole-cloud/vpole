// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import {
  databasePassword,
  functionConnectionsOf,
  network,
  type WrittenFunction,
} from './support/connections'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import { functionRelease, shopHandlers, type Release } from './support/functions'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableComputeProfile,
  availableStorageProfile,
  defaultIsolationScope,
  postgresCluster,
  resourceGroup,
} from './support/resources'
import { tenantSecret } from './support/secrets'
import { ada, alpha, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const id = 'fn-shop-jobs'
const name = 'shop-jobs'
const orders = postgresCluster('pg-orders', group, { name: 'orders-db' })
const reports = postgresCluster('pg-reports', group, { name: 'reports-db' })
const ordersPassword = databasePassword('secret-orders', group, orders)
const reportsPassword = databasePassword('secret-reports', group, reports)
const payments = tenantSecret('secret-payments', group, {
  name: 'payments-key',
  keyNames: ['API_KEY'],
})
const source = {
  type: 'pole/function-app',
  id,
  name,
  resourceGroupId: group.id,
}
const toOrders = network('network-orders', source, { ...orders, group: group.id })
const password = { secretId: ordersPassword.id, secret: ordersPassword.name, key: 'password' }
const configuration = {
  environmentVariables: { LOG_LEVEL: 'info', DB_HOST: 'orders-db.pole.svc', DB_PORT: '5432' },
  secretReferences: {
    DB_PASSWORD: password,
    PAYMENTS_KEY: { secretId: payments.id, secret: payments.name, key: 'API_KEY' },
  } as Release['spec']['configuration']['secretReferences'],
}
const withoutPassword = {
  ...configuration,
  secretReferences: { PAYMENTS_KEY: configuration.secretReferences.PAYMENTS_KEY },
}
const active = { type: 'active', readyAtUtc: '2026-11-01T09:00:00Z' } as const
const starting = { type: 'provisioning', startFailures: null } as const
const failed = {
  type: 'failed',
  failure: { code: 'readiness', message: 'The container answered nothing.', reason: null },
} as const
const release = (
  number: number,
  variables = configuration,
  status: Release['status'] = active,
  handlers = [shopHandlers.create],
) => functionRelease(id, number, handlers, status, { configuration: variables })

const world = (
  api: FakePoleApi,
  {
    releases = [release(5)],
    tenant = alpha,
    connected = true,
    ...changes
  }: Partial<Parameters<typeof functionConnectionsOf>[4]> & {
    releases?: Release[]
    tenant?: Parameters<typeof memberOf>[1]
    connected?: boolean
  } = {},
) => {
  memberOf(api, tenant)
  return functionConnectionsOf(api, group, id, releases, {
    app: { name },
    databases: [orders, reports],
    secrets: [ordersPassword, reportsPassword, payments],
    networks: connected ? [toOrders] : [],
    bound: connected ? [ordersPassword.id, payments.id] : [],
    ...changes,
  })
}

const list = `/functions/${id}/connections`
const put = `/api/v1/function-apps/${name}`
const networks = '/api/v1/resource-connections'
const access = `/api/v1/secrets/${ordersPassword.name}/bindings/access-${ordersPassword.id}`
const row = (page: Page, called: string) =>
  page
    .getByRole('list', { name: 'Connected resources' })
    .getByRole('listitem')
    .filter({ has: page.getByRole('link', { name: called, exact: true }) })
const form = (page: Page, called: string) =>
  page.getByRole('form', { name: `Connection to ${called}` })
const ask = async (page: Page, called = 'orders-db', now = false) => {
  await page
    .getByRole('button', { name: `Disconnect ${called}${now ? ' now' : ''}`, exact: true })
    .click()
  return page.getByRole('dialog', { name: `Disconnect ${called}` })
}
const confirm = (page: Page, now = false) =>
  page
    .getByRole('dialog')
    .getByRole('button', { name: now ? 'Disconnect now' : 'Disconnect', exact: true })
    .click()
const written = (api: FakePoleApi) =>
  api.requestsTo('PUT', put).map(({ body }) => (body as WrittenFunction).spec.configuration)
/** The requests that take the access away. */
const removals = (api: FakePoleApi) => [
  ...api.requestsTo('DELETE', access),
  ...api.requestsTo('DELETE', `${networks}/${toOrders.name}`),
]

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('the list shows variables from secrets, and names a copied host', async ({ page, api }) => {
  world(api)
  await page.goto(`/functions/${id}`)
  await page.getByRole('link', { name: 'All connections' }).click()
  await expect(page).toHaveURL(list)
  await expect(row(page, 'orders-db')).toContainText('DB_PASSWORD')
  await expect(row(page, 'orders-db')).toContainText('DB_HOST has a copy of its host.')
  await expect(row(page, 'orders-db')).toContainText('Connected')
  await expect(row(page, 'payments-key')).toContainText('PAYMENTS_KEY')
  await expect(row(page, 'payments-key')).not.toContainText('copy')
  await page.getByRole('link', { name: 'Configuration' }).first().click()
  await page.getByRole('main').getByRole('link', { name: 'Connections' }).last().click()
  await expect(page).toHaveURL(list)
})

test('a host that nobody recognises is not mentioned', async ({ page, api }) => {
  world(api, {
    releases: [
      release(5, {
        environmentVariables: { DB_URL: 'postgresql://orders-db.pole.svc:5432' } as never,
        secretReferences: {},
      }),
    ],
    bound: [],
  })
  await page.goto(list)
  await expect(row(page, 'orders-db')).toContainText(
    'The function can reach the database, but it may not read its password.',
  )
  await expect(row(page, 'orders-db')).not.toContainText('variable')
  await expect(row(page, 'orders-db')).not.toContainText('copy')
})

test('a database is connected with the keyboard: network, password, and copies of the address', async ({
  page,
  api,
}) => {
  world(api, {
    connected: false,
    releases: [
      release(5, {
        environmentVariables: configuration.environmentVariables,
        secretReferences: {},
      }),
    ],
  })
  await page.goto(list)
  await expect(page.getByText('This function uses no other resource.')).toBeVisible()
  await page.getByRole('link', { name: 'Connect a resource' }).press('Enter')
  await page.getByRole('radio', { name: 'reports-db PostgreSQL' }).focus()
  await page.keyboard.press('Space')
  const fields = form(page, 'reports-db')
  await expect(fields).toContainText(
    'vPole copies Host, Port and Database into the variables. If they change later, change them in Configuration.',
  )
  // DB_HOST is taken, so all names start with the name of the database.
  await expect(fields.getByLabel('Host')).toHaveValue('REPORTS_DB_HOST')
  await fields.getByLabel('User').fill('')
  await expect(fields).toContainText('4 added')
  await expect(fields).toContainText('Release 6 starts, and the live one stays until it is ready')
  await fields.getByLabel('Host').press('Enter')
  await expect(page).toHaveURL(list)
  await expect(
    page.getByText('reports-db is connected, and a new release of shop-jobs starts now.'),
  ).toBeVisible()
  expect(api.requestsTo('POST', networks).map(({ body }) => body)).toEqual([
    {
      name: 'shop-jobs-reports-db',
      source: { kind: 'FunctionApp', name },
      destination: { kind: 'PostgresCluster', name: 'reports-db' },
      endpoint: 'postgres',
    },
  ])
  expect(
    api.requestsTo('POST', `/api/v1/secrets/${reportsPassword.name}/bindings`)[0].body,
  ).toMatchObject({ consumer: { kind: 'FunctionApp', name } })
  expect(written(api)).toEqual([
    {
      environmentVariables: {
        ...configuration.environmentVariables,
        REPORTS_DB_HOST: 'reports-db.pole.svc',
        REPORTS_DB_PORT: '5432',
        REPORTS_DB_NAME: 'postgres',
      },
      secretReferences: { REPORTS_DB_PASSWORD: { secret: reportsPassword.name, key: 'password' } },
    },
  ])
  await expect(row(page, 'reports-db')).toContainText('REPORTS_DB_HOST has a copy of its host.')
})

test('a secret gives its keys, and a name that a plain variable has is refused', async ({
  page,
  api,
}) => {
  world(api, {
    connected: false,
    releases: [release(5, { ...configuration, secretReferences: {} })],
  })
  await page.goto(`${list}/new`)
  await page.getByRole('radio', { name: 'payments-key Secret' }).check()
  const fields = form(page, 'payments-key')
  await expect(fields).not.toContainText('vPole copies')
  await fields.getByLabel('API_KEY').fill('log_level')
  await expect(fields).toContainText('Another variable has this name.')
  await fields.getByLabel('API_KEY').fill('PAYMENTS_KEY')
  await fields.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'payments-key')).toContainText('PAYMENTS_KEY')
  expect(written(api)[0].secretReferences).toEqual({
    PAYMENTS_KEY: { secret: 'payments-key', key: 'API_KEY' },
  })
  expect(api.requestsTo('POST', networks)).toHaveLength(0)
})

test('an open connection gets another variable, and says which one has the host', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(list)
  await page.getByRole('link', { name: 'Edit orders-db' }).click()
  const fields = form(page, 'orders-db')
  await expect(fields).toContainText('DB_HOST has the host already.')
  await expect(fields.getByLabel('Password')).toHaveValue('DB_PASSWORD')
  await expect(fields.getByLabel('Host')).toHaveValue('')
  await fields.getByLabel('Password').fill('PGPASSWORD')
  await fields.getByLabel('Database').fill('PGDATABASE')
  await fields.getByRole('button', { name: 'Save and roll out' }).click()
  await expect(row(page, 'orders-db')).toContainText('PGPASSWORD')
  const [{ environmentVariables, secretReferences }] = written(api)
  expect(environmentVariables).toEqual({
    ...configuration.environmentVariables,
    PGDATABASE: 'postgres',
  })
  expect(Object.keys(secretReferences).sort()).toEqual(['PAYMENTS_KEY', 'PGPASSWORD'])
})

test('two fields with one name are refused, also when the release has that variable', async ({
  page,
  api,
}) => {
  world(api, {
    releases: [
      release(5, {
        ...configuration,
        secretReferences: {
          ...configuration.secretReferences,
          DB_USER: { ...password, key: 'username' },
        },
      }),
    ],
  })
  await page.goto(`${list}/${orders.id}`)
  const fields = form(page, 'orders-db')
  await fields.getByLabel('Password').fill('DB_USER')
  await expect(fields).toContainText('Another variable has this name.')
  await fields.getByRole('button', { name: 'Save and roll out' }).click()
  await expect(fields.locator('[aria-invalid="true"]')).toBeFocused()
  expect(api.requestsTo('PUT', put)).toEqual([])
})

test('a connection that has only copies suggests nothing again, and promises no release without one', async ({
  page,
  api,
}) => {
  world(api, {
    releases: [release(5, withoutPassword)],
    secrets: [payments],
    bound: [payments.id],
  })
  await page.goto(`${list}/${orders.id}`)
  const fields = form(page, 'orders-db')
  const save = fields.getByRole('button', { name: 'Save and roll out' })
  await expect(fields).toContainText('DB_HOST has the host already.')
  await expect(fields.getByLabel('Host')).toHaveValue('')
  await expect(fields.getByLabel('Port')).toHaveValue('')
  await expect(fields).toContainText('Nothing yet')
  await expect(save).toBeDisabled()
  await fields.getByLabel('Host').fill('DB_HOST')
  await expect(fields).toContainText('The newest release has them already')
  await expect(fields).not.toContainText('Release 6 starts')
  await save.click()
  await expect(page.getByText('orders-db is connected to shop-jobs.')).toBeVisible()
  expect(api.requestsTo('PUT', put)).toEqual([])

  await page.goto(`${list}/${orders.id}`)
  await fields.getByLabel('Host').fill('DB_HOST')
  await fields.getByLabel('Database').fill('DB_NAME')
  await expect(fields).toContainText('1 added')
  await expect(fields).toContainText('Release 6 starts')
  await save.click()
  await expect(
    page.getByText('orders-db is connected, and a new release of shop-jobs starts now.'),
  ).toBeVisible()
  expect(written(api)[0].environmentVariables).toEqual({
    ...configuration.environmentVariables,
    DB_NAME: 'postgres',
  })
})

test('a password that is added later gets its usual name', async ({ page, api }) => {
  world(api, { releases: [release(5, withoutPassword)], bound: [payments.id] })
  await page.goto(`${list}/${orders.id}`)
  const fields = form(page, 'orders-db')
  await expect(fields.getByLabel('Password')).toHaveValue('DB_PASSWORD')
  await expect(fields.getByLabel('Host')).toHaveValue('')
  await fields.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(row(page, 'orders-db')).toContainText('DB_PASSWORD')
  expect(written(api)[0].environmentVariables).toEqual(configuration.environmentVariables)
})

test('a save does not drop a variable whose secret was deleted meanwhile', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(`${list}/${orders.id}`)
  const fields = form(page, 'orders-db')
  await fields.getByLabel('Password').fill('PGPASSWORD')
  state.now(
    release(6, {
      ...configuration,
      secretReferences: {
        ...configuration.secretReferences,
        OLD_TOKEN: { secretId: 'secret-old', secret: null, key: 'token' },
      },
    }),
    release(5),
  )
  await fields.getByRole('button', { name: 'Save and roll out' }).click()
  await expect(fields).toContainText(
    'The secret of OLD_TOKEN is gone, so no variable was saved. Remove that variable first.',
  )
  await expect(fields.getByRole('link', { name: 'Remove it first' })).toBeVisible()
  await expect(fields.getByLabel('Password')).toHaveValue('PGPASSWORD')
  expect(api.requestsTo('PUT', put)).toEqual([])
})

test('after a refusal the next press does only the rest, and another resource starts without it', async ({
  page,
  api,
}) => {
  world(api, {
    connected: false,
    releases: [release(5, { ...configuration, secretReferences: {} })],
  })
  api.on(
    'PUT',
    put,
    () => ({ status: 500, body: { status: 500, title: 'The database is busy' } }),
    1,
  )
  await page.goto(`${list}/new`)
  await page.getByRole('radio', { name: 'reports-db PostgreSQL' }).check()
  const connect = () =>
    form(page, 'reports-db').getByRole('button', { name: 'Connect', exact: true })
  await connect().click()
  await expect(form(page, 'reports-db').getByRole('alert')).toContainText(
    'The network access is open already. The next press does only the rest.',
  )
  await page.getByRole('radio', { name: 'payments-key Secret' }).check()
  await expect(form(page, 'payments-key')).toBeVisible()
  await expect(form(page, 'payments-key').getByRole('alert')).toHaveCount(0)
  await page.getByRole('radio', { name: 'reports-db Connected already' }).check()
  await form(page, 'reports-db').getByLabel('Host').fill('REPORTS_HOST')
  await form(page, 'reports-db').getByRole('button', { name: 'Save and roll out' }).click()
  await expect(row(page, 'reports-db')).toContainText('REPORTS_HOST')
  expect(api.requestsTo('POST', networks)).toHaveLength(1)
  expect(api.requestsTo('POST', `/api/v1/secrets/${reportsPassword.name}/bindings`)).toHaveLength(1)
  expect(api.requestsTo('PUT', put)).toHaveLength(2)
})

test('a save whose answer was lost is not sent twice', async ({ page, api }) => {
  const state = world(api, {
    connected: false,
    releases: [release(5, { ...configuration, secretReferences: {} })],
  })
  api.on(
    'PUT',
    put,
    () => {
      state.start({
        environmentVariables: {
          ...configuration.environmentVariables,
          REPORTS_HOST: 'reports-db.pole.svc',
          REPORTS_DB_PORT: '5432',
          REPORTS_DB_NAME: 'postgres',
        },
        secretReferences: Object.fromEntries(
          ['username', 'password'].map((key) => [
            key === 'username' ? 'REPORTS_DB_USER' : 'REPORTS_DB_PASSWORD',
            { secretId: reportsPassword.id, secret: reportsPassword.name, key },
          ]),
        ),
      })
      return { status: 502, body: {} }
    },
    1,
  )
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  const fields = form(page, 'reports-db')
  await fields.getByLabel('Host').fill('REPORTS_HOST')
  await fields.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(fields).toContainText('vPole did not answer, so a step can be done already.')
  // Release 6 has the variables, so nothing has to wait for it.
  await expect(fields).toContainText('The newest release has them already')
  await expect(fields).not.toContainText('Another variable has this name.')
  await fields.getByRole('button', { name: 'Save and roll out' }).click()
  await expect(row(page, 'reports-db')).toContainText('REPORTS_DB_PASSWORD')
  expect(api.requestsTo('PUT', put)).toHaveLength(1)
  expect(api.requestsTo('POST', networks)).toHaveLength(1)
})

test('a connection without variables is complete although its answer was lost', async ({
  page,
  api,
}) => {
  const state = world(api, {
    connected: false,
    releases: [release(5, { ...configuration, secretReferences: {} })],
  })
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  const fields = form(page, 'reports-db')
  for (const label of ['Host', 'Port', 'Database', 'User', 'Password'])
    await fields.getByLabel(label, { exact: true }).fill('')
  await expect(fields).toContainText('reports-db on port 5432')
  // The request arrives, and its answer does not.
  api.on(
    'POST',
    networks,
    () => {
      state.networks.push(network('network-new', source, { ...reports, group: group.id }))
      return { status: 502, body: {} }
    },
    1,
  )
  await fields.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(fields).toContainText('Everything in this form is saved already.')
  await expect(fields).not.toContainText('Name a variable')
  await expect(fields.getByRole('alert')).toHaveCount(0)
  // Nothing is left to save, so the page does not ask before it leaves the form.
  await fields.getByRole('link', { name: 'Show the connections' }).click()
  await expect(row(page, 'reports-db')).toBeVisible()
  expect(api.requestsTo('POST', networks)).toHaveLength(1)
})

test('"Disconnect" takes the access only when the release without the variables is live', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(list)
  const question = await ask(page)
  await expect(question).toContainText('Release 6 starts without these variables:')
  await expect(question.getByRole('list', { name: 'Variables' })).toHaveText('DB_PASSWORD')
  await expect(question).toContainText(
    'When release 6 is live, this page removes the access, and shop-jobs cannot reach orders-db any more. Keep the page of shop-jobs open until then. If the release fails, orders-db stays connected.',
  )
  await expect(question).toContainText(
    'Copied values stay, for example DB_HOST. Remove them in Configuration if the code does not need them.',
  )
  await expect(question).toContainText('The network access then closes at once.')
  await expect(question).not.toContainText('Runs of older releases')
  await confirm(page)
  await expect(row(page, 'orders-db')).toContainText(
    'Release 6 is starting. orders-db stays connected until it is live. Keep the page of shop-jobs open: it removes the access then.',
  )
  expect(written(api)).toEqual([
    {
      environmentVariables: configuration.environmentVariables,
      secretReferences: { PAYMENTS_KEY: { secret: 'payments-key', key: 'API_KEY' } },
    },
  ])
  // Another section of the function does not stop the wait.
  await page.getByRole('link', { name: 'Deployments' }).click()
  await expect(page.getByText('Release 6').first()).toBeVisible()
  expect(removals(api)).toEqual([])
  state.settle('live')
  await expect(page.getByText('orders-db is disconnected from shop-jobs.')).toBeVisible()
  expect(removals(api)).toHaveLength(2)
  await page.getByRole('link', { name: 'Connections' }).click()
  await expect(row(page, 'orders-db')).toHaveCount(0)
  await expect(row(page, 'payments-key')).toBeVisible()
})

test('when the release fails the access stays, and can go after a warning', async ({
  page,
  api,
}) => {
  const state = world(api, {
    releases: [release(5, configuration, active, [shopHandlers.create, shopHandlers.report])],
  })
  await page.goto(list)
  await expect(await ask(page)).toContainText(
    'Runs of older releases that vPole still repeats lose the access too.',
  )
  await confirm(page)
  await expect(row(page, 'orders-db')).toContainText('Release 6 is starting.')
  state.settle('failed')
  await expect(
    page.getByText(
      'orders-db is still connected. Release 6 failed, and release 5 still needs the access, so nothing was removed.',
    ),
  ).toBeVisible()
  await expect(row(page, 'orders-db')).toContainText(
    'Release 6 failed. orders-db stays connected, because release 5 is still live and needs it.',
  )
  expect(removals(api)).toEqual([])
  const warning = await ask(page)
  await expect(warning).toContainText(
    'Release 5 is live and still reads its secrets. Without them no new instance of it can start, so shop-jobs can stop answering.',
  )
  await confirm(page, true)
  await expect(page.getByText('orders-db is disconnected from shop-jobs.')).toBeVisible()
  expect(removals(api)).toHaveLength(2)
  expect(api.requestsTo('PUT', put)).toHaveLength(1)
})

test('a page that was closed while it waited removes nothing, and asks again', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(list)
  await ask(page)
  await confirm(page)
  await expect(row(page, 'orders-db')).toContainText('Release 6 is starting.')
  await page.reload()
  await expect(row(page, 'orders-db')).toContainText(
    'Release 6 is starting without its secrets. orders-db stays connected, because release 5 is still live and needs it.',
  )
  state.settle('live')
  await expect(row(page, 'orders-db')).toContainText('No variable reads its secrets.')
  expect(removals(api)).toEqual([])
  await expect(await ask(page)).toContainText('shop-jobs cannot reach orders-db any more.')
  await confirm(page)
  await expect(row(page, 'orders-db')).toHaveCount(0)
  expect(removals(api)).toHaveLength(2)
  expect(api.requestsTo('PUT', put)).toHaveLength(1)
})

test('after a reload the reader can wait for the same release again, or not wait', async ({
  page,
  api,
}) => {
  world(api, { releases: [release(6, withoutPassword, starting), release(5)] })
  await page.goto(list)
  await expect(await ask(page)).toContainText(
    'When release 6 is live, this page removes the access',
  )
  await confirm(page)
  await expect(row(page, 'orders-db')).toContainText('Keep the page of shop-jobs open')
  expect(removals(api)).toEqual([])
  await expect(await ask(page, 'orders-db', true)).toContainText(
    'Without them no new instance of it can start',
  )
  await confirm(page, true)
  await expect(row(page, 'orders-db')).toHaveCount(0)
  expect(removals(api)).toHaveLength(2)
  expect(api.requestsTo('PUT', put)).toEqual([])
})

test('nothing is removed when somebody saves the variable again meanwhile', async ({
  page,
  api,
}) => {
  const state = world(api)
  await page.goto(list)
  await ask(page)
  await confirm(page)
  await expect(row(page, 'orders-db')).toContainText('Release 6 is starting.')
  state.settle('live')
  // The page reads both releases together.
  state.start(configuration)
  await expect(
    page.getByText(
      'orders-db is still connected. Release 7 reads DB_PASSWORD from it, so nothing was removed.',
    ),
  ).toBeVisible()
  await expect(row(page, 'orders-db')).toContainText('DB_PASSWORD')
  expect(removals(api)).toEqual([])
})

test('an access that somebody removed meanwhile is no problem', async ({ page, api }) => {
  const state = world(api)
  await page.goto(list)
  await ask(page)
  await confirm(page)
  await expect(row(page, 'orders-db')).toContainText('Release 6 is starting.')
  state.bound = state.bound.filter((secret) => secret !== ordersPassword.id)
  state.networks = []
  state.settle('live')
  await expect(page.getByText('orders-db is disconnected from shop-jobs.')).toBeVisible()
  expect(removals(api)).toEqual([])
})

test('a refused removal says so, and the next press does the rest', async ({ page, api }) => {
  const state = world(api)
  await page.goto(list)
  await ask(page)
  await confirm(page)
  await expect(row(page, 'orders-db')).toContainText('Release 6 is starting.')
  api.on(
    'DELETE',
    `${networks}/${toOrders.name}`,
    () => ({
      status: 412,
      headers: { 'Content-Type': 'application/problem+json' },
      body: { status: 412, title: 'Changed', code: 'resource-connections.version-changed' },
    }),
    1,
  )
  state.settle('live')
  await expect(
    page.getByText(
      'orders-db is still connected. The connection was changed at the same moment. Try again.',
    ),
  ).toBeVisible()
  await ask(page)
  await confirm(page)
  await expect(row(page, 'orders-db')).toHaveCount(0)
  expect(api.requestsTo('DELETE', access)).toHaveLength(1)
})

test('while a release starts, variables wait, and a connection without them does not', async ({
  page,
  api,
}) => {
  const toReports = network('network-reports', source, { ...reports, group: group.id })
  world(api, {
    releases: [release(6, configuration, starting), release(5)],
    networks: [toOrders, toReports],
  })
  await page.goto(list)
  await expect(
    page.getByText(
      'Release 6 is starting. You can change variables when it is live or has failed.',
    ),
  ).toBeVisible()
  await expect(page.getByRole('button', { name: 'Disconnect orders-db' })).toBeDisabled()
  await expect(await ask(page, 'reports-db')).toContainText(
    'Values that were copied from it, such as the host and the port, stay in Configuration.',
  )
  await confirm(page)
  await expect(row(page, 'reports-db')).toHaveCount(0)
  expect(api.requestsTo('PUT', put)).toEqual([])
  await page.getByRole('link', { name: 'Edit payments-key' }).click()
  const fields = form(page, 'payments-key')
  await fields.getByLabel('API_KEY').fill('OTHER_KEY')
  await expect(fields).toContainText(
    'Release 6 is starting. You can save variables when it is live or has failed.',
  )
  await expect(fields.getByRole('button', { name: 'Save and roll out' })).toBeDisabled()
})

test('the access of a function that Git owns can be cut, and its variables stay', async ({
  page,
  api,
}) => {
  world(api, {
    app: {
      name,
      gitOps: {
        sourceId: 'source-1',
        sourceUrl: 'https://git.example.com/shop',
        blocker: null,
        pendingRemoval: false,
        configurationApplied: true,
      },
    },
  })
  await page.goto(list)
  await expect(page.getByRole('link', { name: 'Connect a resource' })).toHaveCount(0)
  const question = await ask(page)
  await expect(question).toContainText('These variables stay, because Git manages the function.')
  await expect(question).toContainText('Without the secret no new instance can start')
  await confirm(page)
  await expect(page.getByText('orders-db is disconnected from shop-jobs.')).toBeVisible()
  expect(removals(api)).toHaveLength(2)
  expect(api.requestsTo('PUT', put)).toEqual([])
  await expect(page.getByText(/until it is removed in Git, vPole refuses/i)).toBeVisible()
})

test('a reader sees the connections and no action', async ({ page, api }) => {
  world(api, { tenant: { ...alpha, role: 'Viewer' } })
  await page.goto(list)
  await expect(row(page, 'orders-db')).toContainText('DB_PASSWORD')
  await expect(page.getByRole('button', { name: /Disconnect/ })).toHaveCount(0)
  await expect(page.getByRole('link', { name: /Edit|Connect a resource/ })).toHaveCount(0)
  await page.goto(`${list}/new`)
  await expect(
    page.getByText('Your access does not allow changing the connections of this function.'),
  ).toBeVisible()
})

test('variables of a secret without access are removed before anything else', async ({
  page,
  api,
}) => {
  world(api, { bound: [ordersPassword.id] })
  await page.goto(list)
  await expect(page.getByRole('main')).toContainText(
    'This variable names a secret that is gone or that the function may not read. Until it is removed, vPole refuses every change of the function.',
  )
  await page.getByRole('button', { name: 'Remove the variable' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Remove variable' }).click()
  await expect(
    page.getByText('The variables are removed, and a new release of shop-jobs starts now.'),
  ).toBeVisible()
  expect(Object.keys(written(api)[0].secretReferences)).toEqual(['DB_PASSWORD'])
})

test('a new database can be created on the way, and comes back chosen', async ({ page, api }) => {
  world(api, {
    connected: false,
    releases: [release(5, { ...configuration, secretReferences: {} })],
  })
  api.on('POST', '/api/v1/postgres', () => ({
    status: 202,
    body: { id: reports.id, placement: reports.placement },
  }))
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  api.on('GET', `/api/v1/resource-groups/${group.id}/isolation-scopes`, () => ({
    body: [defaultIsolationScope(group)],
  }))
  await page.goto(`${list}/new`)
  await page.getByRole('link', { name: 'Create a new database' }).click()
  await expect(
    page.getByText('After that you connect the function to this database.'),
  ).toBeVisible()
  await page.getByLabel('Name', { exact: true }).fill('reports-db')
  await page.getByRole('button', { name: 'Create database' }).click()
  await expect(form(page, 'reports-db')).toBeVisible()
  await expect(page).toHaveURL(new RegExp(`^[^?]*${list}/new\\?`))
})

test('typed names survive another section, and leaving asks first', async ({ page, api }) => {
  world(api)
  await page.goto(`${list}/new?type=pole%2Fpostgresql&resource=${reports.id}`)
  await form(page, 'reports-db').getByLabel('Host').fill('REPORTS_HOST')
  await page.getByRole('link', { name: 'Deployments' }).click()
  await page.getByRole('link', { name: /^Connections/ }).click()
  await page.getByRole('link', { name: 'Continue with it' }).click()
  await expect(form(page, 'reports-db').getByLabel('Host')).toHaveValue('REPORTS_HOST')
  const asked: string[] = []
  page.on('dialog', (dialog) => {
    asked.push(dialog.type())
    void dialog.accept()
  })
  await page.reload()
  expect(asked).toEqual(['beforeunload'])
  expect(api.requestsTo('PUT', put)).toEqual([])
})

for (const theme of ['light', 'dark'] as const)
  test(`the connections, their form and the question fit a phone, ${theme}`, async ({
    page,
    api,
  }) => {
    world(api, { releases: [release(6, withoutPassword, failed), release(5)] })
    await useTheme(page, theme)
    await page.setViewportSize(mobile)
    await page.goto(list)
    await expect(row(page, 'orders-db')).toContainText('Release 6 failed.')
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
    const question = await ask(page)
    await expect(question).toContainText('Disconnect now')
    await expectFitsViewport(page)
    await expectReadableText(question)
    await question.getByRole('button', { name: 'Cancel' }).click()
    await page.getByRole('link', { name: 'Edit orders-db' }).click()
    await expect(form(page, 'orders-db')).toContainText('vPole copies')
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })
