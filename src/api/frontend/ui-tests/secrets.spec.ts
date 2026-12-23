// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectSelectedSectionVisible,
  mobile,
  useTheme,
} from './support/layout'
import {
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
  const [deployment] = service.deployments
  const secret = tenantSecret('secret-db', group, {
    name: 'payments-database-credentials-for-the-europe-west-cluster',
    keyNames: ['DATABASE_PASSWORD', 'DATABASE_USER_NAME_WITH_A_VERY_LONG_KEY'],
    currentVersion: 3,
    revision: 3,
  })
  const workspace = (view: string, id: string, section?: string) =>
    `/?view=${view}&resource=${id}&tenant=${alpha.id}${section ? `&section=${section}` : ''}`

  const screens: Record<
    string,
    { url: string; heading: string; ready?: string; open?: (page: Page) => Promise<void> }
  > = {
    'secret catalog': { url: '/?view=secrets', heading: 'Secrets' },
    'secret create': { url: workspace('secrets', 'create'), heading: 'Create Secret' },
    'secret overview': { url: workspace('secrets', secret.id, 'overview'), heading: secret.name },
    'secret bindings': {
      url: workspace('secrets', secret.id, 'bindings'),
      heading: secret.name,
      ready: 'PAYMENTS_DATABASE_PASSWORD_FOR_THE_PRIMARY_REGION',
    },
    'secret projections': {
      url: workspace('secrets', secret.id, 'projections'),
      heading: secret.name,
      ready: 'ProjectionRejectedBecauseTheTargetNamespaceIsTerminating',
    },
    'secret rotation': { url: workspace('secrets', secret.id, 'rotate'), heading: secret.name },
    'secret activity': {
      url: workspace('secrets', secret.id, 'activity'),
      heading: 'Activity',
      ready: 'version: 2 → 3',
    },
    'domain catalog': { url: '/?view=domains', heading: 'Domain zones' },
    'domain reservation': {
      url: workspace('domains', 'create'),
      heading: 'Reserve a domain zone',
    },
    'domain zone ownership': {
      url: workspace('domains', domainZone.id),
      heading: domainZone.domain,
      ready: service.name,
    },
    'domain zone activity': {
      url: workspace('domains', domainZone.id, 'activity'),
      heading: 'Activity',
      ready: `label set to ${domainZone.label}`,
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
          () => ({ body: { items: [secretRotationRecord(secret)], nextCursor: null } }),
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
          if (screen.url.includes('section=')) await expectSelectedSectionVisible(page)
        }
      })
})
