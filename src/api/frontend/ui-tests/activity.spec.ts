// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { auditRecord, resourceGroup, serviceWorkspace, webService } from './support/resources'
import { ada, alpha, emptyOverview, memberOf, noResourceGroups } from './support/world'

const history = '/api/v1/audit-records'
const platformHistory = '/api/v1/platform/audit-records'
const view = '/?view=activity'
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

const tenantHistory = (api: FakePoleApi, items: unknown[] = [deleted]) =>
  api.json('GET', history, { items, nextCursor: null })

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('an owner reads tenant activity, including a deleted resource', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantHistory(api)

  await page.goto(view)

  const entry = page.getByTestId('audit-record-audit-deleted')
  await expect(entry).toContainText('Deletion requested')
  await expect(entry).toContainText('Change accepted')
  await expect(entry).toContainText('By GitOps source source-platform')
  await expect(entry).toContainText('legacy-billing')
  await expect(page.getByRole('main')).not.toContainText('Applied')
})

test('filters are sent to the server and paging follows its cursor', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  api.on('GET', history, (request) =>
    request.query.get('after') === 'cursor-2'
      ? { body: { items: [auditRecord(service, { id: 'audit-older' })], nextCursor: null } }
      : { body: { items: [deleted], nextCursor: 'cursor-2' } },
  )

  await page.goto(view)
  await page.getByLabel('Actor type').selectOption('User')
  await page.getByLabel('Actor ID').fill('user-ada')
  await page.getByLabel('Resource type').selectOption('pole/web-service')
  await page.getByRole('button', { name: 'Apply filters' }).click()
  await expect
    .poll(() => api.requestsTo('GET', history).at(-1)?.query.get('actorId'))
    .toBe('user-ada')
  const filtered = api.requestsTo('GET', history).at(-1)!
  expect(filtered.query.get('actorType')).toBe('User')
  expect(filtered.query.get('subjectType')).toBe('pole/web-service')

  await page.getByRole('button', { name: 'Older activity' }).click()
  await expect(page.getByTestId('audit-record-audit-older')).toBeVisible()
  expect(api.requestsTo('GET', history).at(-1)!.query.get('actorId')).toBe('user-ada')
})

test('the filters share one line on a wide screen, with or without a hint', async ({
  page,
  api,
}) => {
  memberOf(api, alpha)
  noResourceGroups(api)
  tenantHistory(api)
  await page.goto(view)
  const filters = page.getByRole('form', { name: 'Activity filters' })
  await expect(filters.getByText('User, credential, source or component ID.')).toBeVisible()

  const boxes = await filters.locator('input, select, button').evaluateAll((controls) =>
    controls.map((control) => {
      const { left, right, top, height } = control.getBoundingClientRect()
      return { left, right, middle: top + height / 2 }
    }),
  )

  expect(boxes).toHaveLength(6)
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
    page.getByRole('navigation', { name: 'Primary' }).getByRole('button', { name: 'Activity' }),
  ).toHaveCount(0)
  expect(api.requestsTo('GET', history)).toHaveLength(0)
})

test('a refused tenant view explains that the reader lacks access', async ({ page, api }) => {
  memberOf(api, alpha)
  noResourceGroups(api)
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
  api.json('GET', platformHistory, {
    items: [
      {
        id: 'platform-quota',
        actionId: 'pole/tenant-quota.updated',
        occurredAtUtc: '2026-12-09T10:00:00Z',
        actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.test' },
        subjects: [{ type: 'pole/tenant', id: alpha.id, name: alpha.name, resourceGroupId: null }],
        changes: [{ field: 'limits.webServiceCount', values: { before: 'unlimited', after: '3' } }],
        requestContext: {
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
        },
      },
    ],
    nextCursor: null,
  })

  await page.goto('/?view=platform-activity')

  const entry = page.getByTestId('audit-record-platform-quota')
  await expect(entry).toContainText('Updated')
  await expect(entry).toContainText('By ada@example.test on tenant Alpha')
  await expect(entry).toContainText('limits.webServiceCount: unlimited → 3')
  const request = entry.getByRole('group', { name: 'Request' })
  await expect(request).toContainText('From 81.2.69.7 · London, United Kingdom')
  await expect(request).toContainText('User agent: Mozilla/5.0 Console · Session session-ada')
  await expect(request.getByRole('link', { name: 'IP Geolocation by DB-IP' })).toHaveAttribute(
    'href',
    'https://db-ip.com',
  )
  await page.getByLabel('Resource type').selectOption('pole/tenant')
  await page.getByRole('button', { name: 'Apply filters' }).click()
  await expect
    .poll(() => api.requestsTo('GET', platformHistory).at(-1)?.query.get('subjectType'))
    .toBe('pole/tenant')
  expect(api.requestsTo('GET', platformHistory).at(-1)!.headers['x-pole-tenant-id']).toBeUndefined()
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
      .getByRole('button', { name: 'Platform activity' }),
  ).toHaveCount(0)
  expect(api.requestsTo('GET', platformHistory)).toHaveLength(0)
})

test('a web service shows its own activity to a viewer', async ({ page, api }) => {
  memberOf(api, { ...alpha, role: 'Viewer' })
  serviceWorkspace(api, group, [service])

  await page.goto(`/?view=web-services&resource=${service.id}&tenant=${alpha.id}&section=activity`)

  const entry = page.getByTestId(`audit-record-${service.id}-audit-1`)
  await expect(entry).toContainText('Image tag changed')
  await expect(entry).toContainText('image.tag: 1.27 → 1.28')
  await expect(entry).toContainText('environmentVariables changed')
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
    await expect(
      page.getByTestId('audit-record-audit-long').getByRole('group', { name: 'Request' }),
    ).toBeVisible()

    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      await expectReadableText(page.getByRole('main'))
    }
  })
