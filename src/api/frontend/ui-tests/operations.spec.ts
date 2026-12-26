// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableStorageProfile,
  postgresCluster,
  resourceGroup,
  running,
  serviceWorkspace,
} from './support/resources'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const group = resourceGroup('group-data', { name: 'Customer data' })
const cluster = postgresCluster('pg-orders', group, { name: 'orders' })
const { placement } = cluster
const address = `/postgres/${cluster.id}/operations`
const observationPath = `/api/v1/resource-deployments/${placement.deploymentId}/observation`

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  memberOf(api, alpha)
  serviceWorkspace(api, group, [])
  running(api, 'pole/postgresql', cluster, group.id, [placement])
  api.on('GET', '/api/v1/postgres', (request) => ({ body: pageOf(request, [cluster]) }))
  api.json('GET', `/api/v1/postgres/${cluster.id}`, cluster)
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
})

const notReady = () => ({
  deploymentId: placement.deploymentId,
  deploymentRevision: placement.deploymentRevision,
  desiredGeneration: placement.desiredGeneration,
  checkedAtUtc: new Date().toISOString(),
  observationVersion: 2,
  observation: {
    kind: 'Observed',
    ready: false,
    rolloutCurrent: true,
    desiredReplicas: 2,
    currentReplicas: 2,
    updatedReplicas: 2,
    readyReplicas: 0,
    availableReplicas: 0,
    podsTruncated: false,
    pods: [0, 1].map((index) => ({
      name: `orders-7d9f8c6b5-${'x'.repeat(20)}${index}`,
      phase: 'Running',
      ready: false,
      currentGeneration: true,
      restartCount: 12,
      reasons: ['CrashLoopBackOff', 'ReadinessProbeFailedWithAVeryLongReasonCode'],
      releaseId: null,
    })),
    events: [
      { reason: 'Unhealthy', count: 48, lastSeenAtUtc: '2026-11-01T09:00:00Z' },
      { reason: 'BackOffRestartingFailedContainer', count: 12, lastSeenAtUtc: null },
    ],
    eventsUnavailableReason: null,
  },
})

for (const theme of ['light', 'dark'] as const) {
  test(`a workload that is not ready in the ${theme} theme`, async ({ page, api }) => {
    await useTheme(page, theme)
    api.on('GET', observationPath, () => ({ body: notReady() }))
    await page.goto(address)
    const main = page.getByRole('main')
    await main.getByText('Pods and warnings').first().click()
    await expect(main.getByText('Unhealthy').first()).toBeVisible()
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      await expectReadableText(main)
    }
  })

  test(`stale operations in the ${theme} theme`, async ({ page }) => {
    await useTheme(page, theme)
    await page.clock.install()
    await page.goto(address)
    await expect(page.getByTestId(/^operation-row-/).filter({ visible: true })).toHaveCount(1)
    await page.route('**/api/v1/resource-deployments/operations?*', (route) =>
      route.abort('failed'),
    )
    // The page updates itself and says when it cannot.
    await page.clock.runFor(61_000)
    const main = page.getByRole('main')
    await expect(main.getByText('Previous operation state is stale.')).toBeVisible()
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      await expectReadableText(main)
    }
  })
}

test('pods and warnings open with the mouse and toggle with Enter and Space', async ({
  page,
  api,
}) => {
  api.on('GET', observationPath, () => ({ body: notReady() }))
  await page.goto(address)
  const target = page.getByTestId(`health-target-${placement.deploymentId}`).first()
  await expect(target.getByTestId('readiness-status')).toHaveText('Not ready')
  const warnings = target.locator('details')
  const toggle = target.getByText('Pods and warnings')

  await toggle.click()
  await expect(warnings).toHaveAttribute('open', '')
  await toggle.press('Enter')
  await expect(warnings).toHaveJSProperty('open', false)
  await toggle.press('Space')
  await expect(warnings).toHaveAttribute('open', '')
  await expect(warnings.getByText('Unhealthy', { exact: false }).first()).toBeVisible()
})
