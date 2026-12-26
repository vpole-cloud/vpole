// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  auditPage,
  auditRecord,
  resourceGroup,
  serviceWorkspace,
  tenantMembers,
  webService,
} from './support/resources'
import { ada, alpha, emptyOverview, memberOf, noResourceGroups } from './support/world'

const history = '/api/v1/audit-records'
const platformHistory = '/api/v1/platform/audit-records'
const view = '/activity'
const group = resourceGroup('group-apps', { name: 'Applications', resourceCount: 1 })
const service = webService('svc-orders', group, { name: 'orders' })

const deleted = auditRecord(
  { id: 'svc-gone', name: 'legacy-billing', resourceGroupId: group.id },
  {
    id: 'audit-deleted',
    actionId: 'pole/web-service.deletion-requested',
    actor: {
      kind: 'Automation',
      sourceType: 'pole/gitops-source',
      sourceId: 'source-platform',
      runId: 'run-7',
      requestedBy: null,
    },
    changes: [],
  },
)

const tenantHistory = (api: FakePoleApi, items: unknown[] = [deleted]) => {
  tenantMembers(api)
  api.json('GET', history, auditPage(items))
}
const located = {
  clientAddress: '81.2.69.7',
  userAgent: 'Mozilla/5.0 Console',
  sessionId: 'session-ada',
  network: {
    attributes: [
      { name: 'country', value: 'United Kingdom', source: 0 },
      { name: 'city', value: 'London', source: 0 },
    ],
    sources: [
      {
        provider: 'DB-IP',
        database: 'DBIP-City-Lite',
        builtAtUtc: '2026-12-01T00:00:00Z',
        attribution: 'IP Geolocation by DB-IP',
        attributionUrl: 'https://db-ip.com',
      },
    ],
  },
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('an owner reads tenant activity, including a deleted resource', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantHistory(api)

  await page.goto(view)

  const entry = page.getByTestId('audit-record-audit-deleted')
  await expect(entry).toContainText('GitOps started the deletion of legacy-billing')
  await expect(page.getByRole('main')).toContainText(
    'Each record is an action that vPole accepted.',
  )
  await expect(page.getByRole('main')).toContainText('Kept for 365 days.')
  await expect(page.getByRole('main')).not.toContainText(/Applied|Deployed/)
})

test('a deleted resource leads to the page that says it is gone', async ({ page, api }) => {
  memberOf(api, alpha)
  serviceWorkspace(api, group, [service])
  tenantHistory(api)
  api.problem('GET', '/api/v1/web-services/svc-gone', 404, { detail: 'Not found.' })

  await page.goto(view)
  await page.getByRole('link', { name: 'legacy-billing' }).click()

  await expect(page).toHaveURL('/web-services/svc-gone')
  await expect(page.getByRole('main')).toContainText(/not found|does not exist|no longer/i)
})

test('a record opens by keyboard and says whether it is open', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantHistory(api, [auditRecord(service, { requestContext: located })])

  await page.goto(view)

  const entry = page.getByTestId(`audit-record-${service.id}-audit-1`)
  const details = entry.getByRole('button', {
    name: 'Details: ada changed the image of orders to 1.28',
  })
  await expect(details).toHaveAttribute('aria-expanded', 'false')
  // The credit of the location data does not wait for a record to be opened.
  await expect(page.getByRole('link', { name: 'IP Geolocation by DB-IP' })).toHaveAttribute(
    'href',
    'https://db-ip.com',
  )
  await expect(entry).not.toContainText('81.2.69.7')

  await details.focus()
  await page.keyboard.press('Enter')

  await expect(details).toHaveAttribute('aria-expanded', 'true')
  await expect(details).toBeFocused()
  await expect(entry.getByRole('row', { name: 'Image 1.27 1.28' })).toBeVisible()
  await expect(
    entry.getByRole('row', { name: 'Environment variables Value is not recorded' }),
  ).toBeVisible()
  for (const text of ['ada@example.com', '81.2.69.7', 'London, United Kingdom', 'session-ada'])
    await expect(entry).toContainText(text)
  await page.keyboard.press('Space')
  await expect(details).toHaveAttribute('aria-expanded', 'false')
})

test('filters and pages live in the address', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantMembers(api)
  api.on('GET', history, (request) =>
    request.query.get('after') === 'cursor-2'
      ? { body: auditPage([auditRecord(service, { id: 'audit-older' })]) }
      : { body: auditPage([deleted], 'cursor-2') },
  )
  const last = () => api.requestsTo('GET', history).at(-1)!.query

  await page.goto(view)
  await page.getByLabel('Who').selectOption('ada')
  await page.getByLabel('Resource').selectOption('Web services')
  await page.getByLabel('When').selectOption('Last 7 days')
  await expect(page).toHaveURL(`${view}?who=user%3Auser-ada&resource=pole%2Fweb-service&when=7d`)
  await expect.poll(() => last().get('from')).not.toBeNull()
  expect(last().get('actorType')).toBe('User')
  expect(last().get('actorId')).toBe('user-ada')
  expect(last().get('subjectType')).toBe('pole/web-service')
  const from = last().get('from')

  await page.getByRole('button', { name: 'Show older' }).click()
  await expect(page.getByTestId('audit-record-audit-older')).toBeVisible()
  expect(last().get('actorId')).toBe('user-ada')
  expect(last().get('from')).toBe(from)

  await page.reload()
  await expect(page.getByTestId('audit-record-audit-older')).toBeVisible()
  await expect(page.getByLabel('Who')).toHaveValue('user:user-ada')
  await page.goBack()
  await expect(page.getByTestId('audit-record-audit-deleted')).toBeVisible()
})

test('the filters share one line on a wide screen, also with chosen dates', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantHistory(api)
  await page.goto(`${view}?from=2026-12-01&to=2026-12-02`)
  const filters = page.getByRole('group', { name: 'Activity filters' })
  await expect(filters.getByLabel('From')).toHaveValue('2026-12-01')

  const boxes = await filters.locator('input, select').evaluateAll((controls) =>
    controls.map((control) => {
      const { left, right, top, height } = control.getBoundingClientRect()
      return { left, right, middle: top + height / 2 }
    }),
  )

  expect(boxes).toHaveLength(5)
  const middles = boxes.map((box) => box.middle)
  expect(Math.max(...middles) - Math.min(...middles)).toBeLessThan(2)
  boxes.slice(1).forEach((box, index) => expect(box.left).toBeGreaterThan(boxes[index].right))
})

test('a viewer has no tenant activity view', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  emptyOverview(api)

  await page.goto('/')

  await expect(page.getByRole('navigation', { name: 'Primary' })).toBeVisible()
  await expect(
    page.getByRole('navigation', { name: 'Primary' }).getByRole('link', { name: 'Activity' }),
  ).toHaveCount(0)
  expect(api.requestsTo('GET', history)).toHaveLength(0)
})

test('a refused tenant view explains that the reader lacks access', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantMembers(api)
  api.problem('GET', history, 403, {
    detail: 'Your role in the active tenant does not allow this action.',
    code: 'tenant.authorization.permission-required',
  })

  await page.goto(view)

  await expect(page.getByRole('main')).toContainText(
    'Your access does not include tenant activity.',
  )
})

test('a platform administrator reads platform activity', async ({ page, api, signIn }) => {
  await signIn({ ...ada, roles: ['pole-platform-admin'] })
  memberOf(api, alpha)
  noResourceGroups(api)
  api.json('GET', `${platformHistory}/people`, {
    items: [{ userId: 'user-ada', email: 'ada@example.com' }],
    isTruncated: false,
  })
  api.json(
    'GET',
    platformHistory,
    auditPage([
      {
        id: 'platform-quota',
        actionId: 'pole/tenant-quota.updated',
        occurredAtUtc: '2026-12-09T10:00:00Z',
        actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
        subjects: [{ type: 'pole/tenant', id: alpha.id, name: alpha.name, resourceGroupId: null }],
        changes: [{ field: 'limits.webServiceCount', values: { before: 'unlimited', after: '3' } }],
        requestContext: located,
      },
    ]),
  )

  await page.goto('/admin/activity')

  const entry = page.getByTestId('audit-record-platform-quota')
  await expect(entry).toContainText(
    `ada changed the limits of ${alpha.name}: web services from no limit to 3`,
  )
  await entry.getByRole('button').click()
  await expect(entry).toContainText('London, United Kingdom')
  await page.getByLabel('Resource').selectOption('Tenants')
  await expect
    .poll(() => api.requestsTo('GET', platformHistory).at(-1)?.query.get('subjectType'))
    .toBe('pole/tenant')
  for (const { headers } of api.requestsTo('GET', platformHistory))
    expect(headers['x-pole-tenant-id']).toBeUndefined()
})

test('a tenant owner has no platform activity view', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantHistory(api)

  await page.goto(view)
  await expect(page.getByTestId('audit-record-audit-deleted')).toBeVisible()

  await expect(
    page
      .getByRole('navigation', { name: 'Primary' })
      .getByRole('link', { name: 'Platform activity' }),
  ).toHaveCount(0)
  expect(api.requestsTo('GET', platformHistory)).toHaveLength(0)
})

test('a web service shows its own activity to a viewer', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  serviceWorkspace(api, group, [service])

  await page.goto(`/web-services/${service.id}/activity`)

  const entry = page.getByTestId(`audit-record-${service.id}-audit-1`)
  await expect(entry).toContainText('ada changed the image to 1.28')
  await entry.getByRole('button').click()
  await expect(entry).toContainText('Value is not recorded')
  // A viewer cannot open the activity of the tenant.
  await expect(entry.getByRole('link')).toHaveCount(0)
  const [request] = api.requestsTo('GET', `${history}/resource`)
  expect(request.query.get('resourceType')).toBe('pole/web-service')
  expect(request.query.get('resourceId')).toBe(service.id)
})

for (const theme of ['light', 'dark'] as const)
  test(`long activity fits desktop and phone in the ${theme} theme`, async ({ page, api }) => {
    await useTheme(page, theme)
    memberOf(api, alpha)
    noResourceGroups(api)
    const long = auditRecord(
      { id: 'svc-long', name: 'payments-gateway-'.repeat(6), resourceGroupId: group.id },
      {
        id: 'audit-long',
        actor: {
          kind: 'Credential',
          credentialType: 'pole/web-service-deployment-token',
          credentialId: 'token-1',
          name: 'release-pipeline-'.repeat(5),
        },
        changes: [
          {
            field: 'image.tag',
            values: { before: `sha256-${'a'.repeat(64)}`, after: `sha256-${'b'.repeat(64)}` },
          },
        ],
        requestContext: {
          clientAddress: '2001:4860:4860:0000:0000:0000:0000:8888',
          userAgent: 'release-agent/' + 'x'.repeat(243),
          sessionId: null,
          network: {
            attributes: [
              {
                name: 'city',
                value: 'Llanfairpwllgwyngyllgogerychwyrndrobwllllantysiliogogogoch',
                source: 0,
              },
              {
                name: 'asName',
                value: 'Exceptionally-Long-Network-Operator-Name-'.repeat(3),
                source: 0,
              },
            ],
            sources: [
              {
                provider: 'Operator',
                database: 'city',
                builtAtUtc: '2026-12-01T00:00:00Z',
                attribution: 'IP address data from a provider with a deliberately long credit line',
                attributionUrl: 'https://example.com/' + 'credits/'.repeat(10),
              },
            ],
          },
        },
      },
    )
    tenantHistory(api, [long, deleted])

    await page.goto(view)
    await expect(page.getByTestId('audit-record-audit-long')).toBeVisible()
    await page.getByTestId('audit-record-audit-long').getByRole('button').click()
    await expect(page.getByTestId('audit-record-audit-long')).toContainText('release-agent/')

    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      await expectReadableText(page.getByRole('main'))
    }
  })
