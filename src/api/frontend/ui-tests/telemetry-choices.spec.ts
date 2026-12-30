// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { versionOf } from '../src/modules/telemetry/api'
import { both, chosen } from '../src/modules/telemetry/choice'
import type {
  TelemetryBinding,
  TelemetryDestination,
  TelemetryGroupDefault,
  TelemetrySignals,
} from '../src/modules/telemetry/types'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  auditPage,
  postgresCluster,
  resourceGroup,
  running,
  serviceWorkspace,
  webService,
} from './support/resources'
import { tenantSecret } from './support/secrets'
import {
  delivering,
  deliveryState,
  groupDefault,
  minutesAgo,
  seen,
  serviceTelemetry,
  signalsOf,
  telemetryBinding,
  telemetryDestination,
} from './support/telemetry'
import { ada, alpha, memberOf } from './support/world'

const group = resourceGroup('group-apps', { name: 'Applications' })
const checkout = webService('svc-checkout', group, { name: 'checkout' })
const orders = postgresCluster('pg-orders', group, { name: 'orders' })
const token = tenantSecret('secret-telemetry', group, {
  name: 'telemetry-token',
  keyNames: ['authorization'],
})
const v1 = '/api/v1/telemetry'

const arriving = (signals: TelemetrySignals) =>
  deliveryState(Object.fromEntries(chosen(signals).map((signal) => [signal, delivering()])))

/**
 * Remembers destinations and choices, and answers what a service sends as the server works it out. Everything
 * that is sent arrives.
 */
const telemetryServer = (api: FakePoleApi, first: TelemetryDestination[] = []) => {
  const destinations = [...first]
  const choices = new Map<string, TelemetryBinding>()
  let ofGroup: TelemetryGroupDefault | null = null
  let made = 0
  /** Unlike the server, it also refuses a change without a version: the console always sends one. */
  const refusal = (
    { headers }: { headers: Record<string, string> },
    saved: { id: string; revision: number } | null | undefined,
    ownerId: string,
  ) =>
    headers['if-match'] === versionOf(saved ?? null, ownerId)
      ? null
      : {
          status: 412,
          headers: { 'Content-Type': 'application/problem+json' },
          body: { status: 412, title: 'It changed after you read it' },
        }
  const store = (id: string, delivery: TelemetryBinding['delivery']) => {
    const saved = choices.get(id)
    choices.set(
      id,
      telemetryBinding(delivery, {
        id: saved?.id ?? `choice-${++made}`,
        revision: (saved?.revision ?? 0) + 1,
      }),
    )
  }
  const reference = (id: string) => seen(destinations.find((item) => item.id === id)!)
  const effective = (type: string, id: string) => {
    const binding = choices.get(id) ?? null
    const own = binding?.delivery
    const from = own ?? (ofGroup && { kind: 'Destination' as const, ...ofGroup })
    return serviceTelemetry(type, id, {
      binding,
      effective: !from
        ? { kind: 'NotConfigured' }
        : from.kind === 'OptedOut'
          ? { kind: 'OptedOut' }
          : {
              kind: 'Delivered',
              source: own ? 'Resource' : 'ResourceGroup',
              destination: from.destination,
              signals: from.signals,
              delivery: arriving(both(from.signals, signalsOf(type))),
            },
    })
  }

  api.on('GET', `${v1}/destinations`, () => ({
    body: { items: destinations, totalCount: destinations.length, pageNumber: 1, pageSize: 100 },
  }))
  api.on('GET', new RegExp(`^${v1}/destinations/[^/]+$`), ({ path }) => ({
    body: destinations.find(({ id }) => path.endsWith(id)),
  }))
  api.json('GET', new RegExp(`^${v1}/destinations/[^/]+/users$`), {
    visible: { items: [], totalCount: 0, pageNumber: 1, pageSize: 20 },
    hiddenUsers: false,
  })
  api.on('POST', `${v1}/destinations`, ({ body }) => {
    const { name, settings } = body as TelemetryDestination
    const created = telemetryDestination(`otlp-${name}`, { name, settings })
    destinations.push(created)
    return { status: 201, body: created }
  })
  api.on('GET', `${v1}/bindings`, ({ query }) => ({
    body: effective(query.get('resourceType')!, query.get('resourceId')!),
  }))
  api.on('PUT', `${v1}/bindings`, (request) => {
    const { resourceType, resourceId, delivery } = request.body as {
      resourceType: string
      resourceId: string
      delivery:
        | { kind: 'OptedOut' }
        | { kind: 'Destination'; destinationId: string; signals: TelemetrySignals }
    }
    const refused = refusal(request, choices.get(resourceId), resourceId)
    if (refused) return refused
    store(
      resourceId,
      delivery.kind === 'OptedOut'
        ? delivery
        : {
            kind: 'Destination',
            destination: reference(delivery.destinationId),
            signals: delivery.signals,
          },
    )
    return { body: effective(resourceType, resourceId) }
  })
  api.on('DELETE', `${v1}/bindings`, (request) => {
    const id = request.query.get('resourceId')!
    const refused = refusal(request, choices.get(id), id)
    if (refused) return refused
    choices.delete(id)
    return { status: 204 }
  })
  const defaults = `${v1}/group-defaults/${group.id}`
  api.on('GET', defaults, () =>
    ofGroup
      ? { body: ofGroup }
      : {
          status: 404,
          headers: { 'Content-Type': 'application/problem+json' },
          body: { status: 404, code: 'telemetry.group-default-not-found' },
        },
  )
  api.on('PUT', defaults, (request) => {
    const { delivery } = request.body as {
      delivery: { destinationId: string; signals: TelemetrySignals }
    }
    const refused = refusal(request, ofGroup, group.id)
    if (refused) return refused
    ofGroup = groupDefault(group.id, reference(delivery.destinationId), {
      signals: delivery.signals,
      delivery: arriving(delivery.signals),
      revision: (ofGroup?.revision ?? 0) + 1,
    })
    return { body: ofGroup }
  })
  api.json('GET', `${defaults}/services`, {
    followDefault: {
      count: 1,
      first: [{ resourceType: 'pole/web-service', resourceId: checkout.id, name: checkout.name }],
    },
    ownDestination: { count: 0, first: [] },
    optedOut: { count: 0, first: [] },
  })
  return {
    /** Somebody else removes the choice of a service and makes it again, so its revision is 1 as before. */
    makeAgain: (id: string, delivery: TelemetryBinding['delivery']) => {
      choices.delete(id)
      store(id, delivery)
    },
  }
}

const workspace = (api: FakePoleApi) => {
  memberOf(api, alpha)
  serviceWorkspace(api, group, [checkout])
  api.json('GET', '/api/v1/secrets', { items: [token], nextCursor: null })
  api.onlyFor(
    'GET',
    '/api/v1/audit-records/resource',
    ({ query }) => query.get('resourceType') === 'pole/telemetry-destination',
    () => ({ body: auditPage([]) }),
  )
}

/** The block on the page of a service or a group. */
const block = (page: Page) => page.getByRole('region', { name: 'Telemetry', exact: true })
const choose = (page: Page, name: string) => page.getByRole('radio', { name }).check()
const save = (page: Page) => page.getByRole('button', { name: 'Save', exact: true }).click()

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('a destination is created, chosen for a group, replaced for one service and turned off', async ({
  page,
  api,
}) => {
  workspace(api)
  telemetryServer(api, [telemetryDestination('otlp-audit', { name: 'audit-otlp' })])

  // Nobody has chosen anything yet.
  await page.goto('/web-services/svc-checkout')
  await expect(block(page)).toContainText('Applications has no default')

  await page.getByRole('link', { name: 'Telemetry', exact: true }).click()
  await page.getByRole('link', { name: 'New destination' }).click()
  await page.getByLabel('Name', { exact: true }).fill('main-otlp')
  await page.getByLabel('OTLP endpoint').fill('https://otlp.example.net/otlp')
  await page.getByRole('button', { name: 'Create destination' }).click()
  await expect(page.getByRole('heading', { name: 'main-otlp', level: 1 })).toBeVisible()

  await page.goto('/resource-groups/group-apps/configuration')
  await block(page).getByRole('link', { name: 'Choose a default' }).click()
  await expect(page).toHaveURL('/resource-groups/group-apps/telemetry')
  await choose(page, 'A destination')
  await page
    .getByLabel('Destination', { exact: true })
    .selectOption({ label: 'main-otlp, Applications' })
  await page.getByRole('button', { name: /^Save/ }).click()
  await expect(page).toHaveURL('/resource-groups/group-apps/configuration')
  await expect(block(page)).toContainText('main-otlp')

  await page.goto('/web-services/svc-checkout')
  await expect(block(page)).toContainText('To main-otlp, the default of Applications')
  await expect(block(page)).toContainText('Delivering')

  await block(page).getByRole('link', { name: 'Change' }).click()
  await expect(page).toHaveURL('/web-services/svc-checkout/telemetry')
  await choose(page, 'Own destination')
  await page
    .getByLabel('Destination', { exact: true })
    .selectOption({ label: 'audit-otlp, Applications' })
  await page.getByRole('checkbox', { name: 'Traces' }).uncheck()
  await save(page)
  await expect(page).toHaveURL('/web-services/svc-checkout')
  await expect(block(page)).toContainText('To audit-otlp')
  await expect(block(page)).not.toContainText('the default of')
  expect(api.requestsTo('PUT', `${v1}/bindings`).at(-1)!.body).toEqual({
    resourceType: 'pole/web-service',
    resourceId: 'svc-checkout',
    delivery: {
      kind: 'Destination',
      destinationId: 'otlp-audit',
      signals: { logs: true, metrics: true, traces: false },
    },
  })

  await block(page).getByRole('link', { name: 'Change' }).click()
  await choose(page, 'Nowhere')
  await save(page)
  await expect(block(page)).toContainText('Turned off')
  expect(api.requestsTo('PUT', `${v1}/bindings`).at(-1)!.body).toMatchObject({
    delivery: { kind: 'OptedOut' },
  })

  // And back to the group.
  await block(page).getByRole('link', { name: 'Change' }).click()
  await choose(page, 'Default of the group')
  await save(page)
  await expect(block(page)).toContainText('To main-otlp, the default of Applications')
})

test('a service from Git can be changed here until Git declares its telemetry too', async ({
  page,
  api,
}) => {
  workspace(api)
  const gitOps = {
    sourceId: 'source-shop',
    sourceUrl: 'https://github.com/example/shop',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  api.json('GET', `/api/v1/web-services/${checkout.id}`, { ...checkout, gitOps })
  telemetryServer(api, [telemetryDestination('otlp-main', { name: 'main-otlp' })])
  await page.goto('/web-services/svc-checkout')
  await block(page).getByRole('link', { name: 'Choose a destination' }).click()
  await choose(page, 'Nowhere')
  await save(page)
  await expect(block(page)).toContainText('Turned off')
  await expect(block(page).getByRole('link', { name: 'Change' })).toBeVisible()

  api.json(
    'GET',
    `${v1}/bindings`,
    serviceTelemetry('pole/web-service', checkout.id, {
      binding: telemetryBinding({ kind: 'OptedOut' }, { gitOps }),
      effective: { kind: 'OptedOut' },
    }),
  )
  await page.reload()
  await expect(block(page)).toContainText('change it in Git')
  await expect(block(page).getByRole('link', { name: 'Change' })).toHaveCount(0)
})

test('the choice of a database is saved for its ID, although its name is what people see', async ({
  page,
  api,
}) => {
  workspace(api)
  api.json('GET', `/api/v1/postgres/${orders.id}`, orders)
  running(api, 'pole/postgresql', orders, group.id, [orders.placement])
  telemetryServer(api, [telemetryDestination('otlp-main', { name: 'main-otlp' })])
  await page.goto('/postgres/pg-orders')
  await expect(page.getByRole('heading', { name: 'orders', level: 1 })).toBeVisible()
  await block(page).getByRole('link', { name: 'Choose a destination' }).click()
  await page
    .getByLabel('Destination', { exact: true })
    .selectOption({ label: 'main-otlp, Applications' })
  await expect(page.getByRole('checkbox', { name: 'Traces' })).toBeDisabled()
  await save(page)
  await expect(block(page)).toContainText('To main-otlp')
  expect(api.requestsTo('PUT', `${v1}/bindings`)[0].body).toEqual({
    resourceType: 'pole/postgresql',
    resourceId: 'pg-orders',
    delivery: {
      kind: 'Destination',
      destinationId: 'otlp-main',
      signals: { logs: true, metrics: true, traces: false },
    },
  })
})

test('an old page cannot replace a choice that was made again, and asks which one to keep', async ({
  page,
  api,
}) => {
  workspace(api)
  const main = telemetryDestination('otlp-main', { name: 'main-otlp' })
  const others = telemetryServer(api, [main])
  others.makeAgain(checkout.id, { kind: 'OptedOut' })
  await page.goto('/web-services/svc-checkout/telemetry')
  await choose(page, 'Own destination')
  await page
    .getByLabel('Destination', { exact: true })
    .selectOption({ label: 'main-otlp, Applications' })
  await page.getByRole('checkbox', { name: 'Traces' }).uncheck()

  others.makeAgain(checkout.id, {
    kind: 'Destination',
    destination: seen(main),
    signals: signalsOf('pole/web-service'),
  })
  const question = page.getByText('Somebody else changed this choice')
  await expect(question).toHaveCount(0)
  await save(page)
  await expect(question).toBeVisible()
  expect(api.requestsTo('PUT', `${v1}/bindings`)).toHaveLength(1)
  await expect(page.getByRole('checkbox', { name: 'Traces' })).not.toBeChecked()

  await page.getByRole('button', { name: 'Keep my choice' }).click()
  await save(page)
  await expect(page).toHaveURL('/web-services/svc-checkout')
  await expect(block(page)).toContainText('To main-otlp')
  const versions = api.requestsTo('PUT', `${v1}/bindings`).map(({ headers }) => headers['if-match'])
  expect(versions).toEqual(['"choice-1.1"', '"choice-2.1"'])
})

test('a draft survives other sections, marks Overview and asks before the reader leaves', async ({
  page,
  api,
}) => {
  workspace(api)
  telemetryServer(api, [telemetryDestination('otlp-main', { name: 'main-otlp' })])
  await page.goto('/web-services/svc-checkout/telemetry')
  const destination = page.getByLabel('Destination', { exact: true })
  await destination.selectOption({ label: 'main-otlp, Applications' })
  const sections = page.getByRole('navigation', { name: 'checkout sections' })
  await sections.getByRole('link', { name: 'Logs' }).click()
  await expect(destination).toBeHidden()
  await expect(sections.getByRole('link', { name: /Overview/ })).toContainText('unsaved')
  await sections.getByRole('link', { name: /Overview/ }).click()
  await block(page).getByRole('link', { name: 'Choose a destination' }).click()
  await expect(destination).toHaveValue('otlp-main')

  await page.getByRole('link', { name: 'Secrets', exact: true }).click()
  const question = page.getByRole('dialog')
  await expect(question).toContainText('Telemetry of checkout')
})

test('a metrics port that everyone can open comes with a warning', async ({ page, api }) => {
  workspace(api)
  telemetryServer(api)
  await page.goto('/web-services/svc-checkout/telemetry')
  await page.getByRole('link', { name: 'add a metrics port' }).click()
  await expect(page).toHaveURL('/web-services/svc-checkout/configuration')
  const warning = page.getByText('Anyone on the internet can read these metrics.')
  const applicationPort = await page.getByLabel('Application port').inputValue()
  await page.getByLabel('Who can open it').selectOption('Public')
  await page.getByLabel('Metrics port').fill(applicationPort)
  await expect(warning).toBeVisible()
  await page.getByLabel('Metrics port').fill('9100')
  await expect(warning).toBeHidden()
  await expect(page.getByText('Metrics from port 9100, path /metrics')).toBeVisible()

  // The fake API refuses a field that the contract does not have, as the server does.
  api.json(
    'PUT',
    `/api/v1/web-services/${checkout.name}`,
    { id: checkout.id, resourceRevision: 2, placement: checkout.placement },
    202,
  )
  await page.getByRole('button', { name: /^Save/ }).click()
  await expect
    .poll(() => api.requestsTo('PUT', `/api/v1/web-services/${checkout.name}`).length)
    .toBe(1)
  expect(api.requestsTo('PUT', `/api/v1/web-services/${checkout.name}`)[0].body).toMatchObject({
    spec: { metrics: { port: 9100, path: '/metrics' } },
  })
})

test('dropped data leads to the section of the Guide about the header', async ({ page, api }) => {
  workspace(api)
  const main = telemetryDestination('otlp-main', { name: 'main-otlp' })
  api.on('GET', `${v1}/bindings`, () => ({
    body: serviceTelemetry('pole/web-service', checkout.id, {
      effective: {
        kind: 'Delivered',
        source: 'ResourceGroup',
        destination: seen(main),
        signals: signalsOf('pole/web-service'),
        delivery: arriving(signalsOf('pole/web-service')),
      },
      droppedWithoutHeader: {
        logs: null,
        metrics: null,
        traces: { count: 1240, sinceUtc: minutesAgo(30), lastAtUtc: minutesAgo(1) },
      },
    }),
  }))
  await page.goto('/web-services/svc-checkout')
  await expect(block(page)).toContainText('About 1,240 spans')
  await block(page).getByRole('link', { name: 'Read more' }).click()
  await expect(page).toHaveURL('/guide/telemetry#the-header-of-vpole')
  await expect(page.getByRole('heading', { name: 'The header of vPole' })).toBeFocused()
})

test.describe('telemetry on the pages of services and groups fits desktop and phone', () => {
  const screens = {
    'the block of a web service': '/web-services/svc-checkout',
    'the form of a web service': '/web-services/svc-checkout/telemetry',
    'the block of a database': '/postgres/pg-orders',
    'the form of a database': '/postgres/pg-orders/telemetry',
    'the block of a group': '/resource-groups/group-apps/configuration',
    'the form of a group': '/resource-groups/group-apps/telemetry',
  }
  for (const [name, path] of Object.entries(screens))
    test(name, async ({ page, api }) => {
      workspace(api)
      api.json('GET', `/api/v1/postgres/${orders.id}`, orders)
      running(api, 'pole/postgresql', orders, group.id, [orders.placement])
      telemetryServer(api, [
        telemetryDestination('otlp-main', { name: 'main-otlp-of-the-europe-west-region' }),
      ])
      for (const size of [desktop, mobile])
        for (const theme of ['light', 'dark'] as const) {
          await page.setViewportSize(size)
          await useTheme(page, theme)
          await page.goto(path)
          await expect(
            path.endsWith('telemetry')
              ? page.getByRole('radiogroup').first()
              : block(page).getByRole('link').first(),
          ).toBeVisible()
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
        }
    })
})
