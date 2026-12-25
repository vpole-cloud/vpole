// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableStorageProfile,
  operation,
  placement,
  postgresCluster,
  resourceGroup,
  running,
  serviceWorkspace,
} from './support/resources'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const group = resourceGroup('group-data', { name: 'Customer data' })
const failed = {
  status: 'Failed',
  desiredGeneration: 2,
  observedGeneration: 1,
  failureCode: 'TargetUnavailable',
  failedAttempts: 2,
  retryable: true,
  retryNotBeforeUtc: '2026-12-24T10:32:15Z',
}

/** A PostgreSQL deployment whose state the test changes while its page is open. */
const world = (api: FakePoleApi, role: 'Owner' | 'Viewer' = 'Owner') => {
  let current = postgresCluster('pg-orders', group, {
    name: 'orders',
    placement: placement('pg-orders', group, failed),
  })
  memberOf(api, { ...alpha, role })
  serviceWorkspace(api, group, [])
  running(api, 'pole/postgresql', current, group.id, [current.placement])
  api.on('GET', '/api/v1/postgres', (request) => ({ body: pageOf(request, [current]) }))
  api.on('GET', '/api/v1/postgres/pg-orders', () => ({ body: current }))
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.json('GET', '/api/v1/storage-profiles', [availableStorageProfile])
  const become = (changes: Record<string, unknown>) => {
    current = { ...current, placement: placement('pg-orders', group, changes) }
  }
  return { become, deployment: () => current }
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

test('a failing PostgreSQL deployment shows its retry and recovers without a trace', async ({
  page,
  api,
}) => {
  const { become, deployment } = world(api)
  const retry = '/api/v1/resource-deployments/pg-orders-deployment/retry'
  api.on('POST', retry, () => {
    become({
      ...failed,
      status: 'Reconciling',
      failureCode: null,
      retryable: false,
      retryNotBeforeUtc: null,
      deploymentRevision: 2,
    })
    const { placement: pending } = deployment()
    return {
      status: 202,
      body: operation('pole/postgresql', deployment(), group.id, pending).deployment,
    }
  })
  const main = page.getByRole('main')
  const status = main.getByTestId('deployment-status')

  await page.goto('/postgres')
  await expect(status).toHaveText('Retrying')
  await main.getByRole('link', { name: 'orders' }).click()

  // The page shows the status once, beside the name.
  await expect(status).toHaveText('Retrying')
  await expect(main.getByText('The last attempt failed: TargetUnavailable.')).toBeVisible()
  await expect(main.getByText(/Next attempt after .*\d:32:15/)).toBeVisible()
  await expect(main.getByRole('alert')).toHaveCount(0)
  for (const viewport of [desktop, mobile]) {
    await page.setViewportSize(viewport)
    await expectFitsViewport(page)
    for (const theme of ['light', 'dark'] as const) {
      await useTheme(page, theme)
      await expectReadableText(main)
    }
  }

  await main.getByRole('button', { name: 'Retry now' }).click()
  await expect(main.getByText('The next attempt is in progress.')).toBeVisible()
  await expect(status).toHaveText('Retrying')
  await expect(main.getByRole('button', { name: 'Retry now' })).toHaveCount(0)
  const [sent] = api.requestsTo('POST', retry)
  expect(sent.query.get('expectedRevision')).toBe('1')
  expect(sent.query.get('expectedOperation')).toBe('Apply')

  // The page reads the result by itself.
  become({ desiredGeneration: 2, observedGeneration: 2, deploymentRevision: 3 })
  await expect(status).toHaveText('Deployed')
  await expect(main.getByText('attempt')).toHaveCount(0)
})

test('a final failure is red and explains the way out', async ({ page, api }) => {
  const { become } = world(api)
  become({
    ...failed,
    failureCode: 'ManifestInvalid',
    failedAttempts: 1,
    retryable: false,
    retryNotBeforeUtc: null,
  })
  await page.goto('/postgres/pg-orders')
  await expect(page.getByTestId('deployment-status')).toHaveText('Failed')
  await expect(page.getByRole('alert')).toContainText(
    'Reconciliation failed: ManifestInvalid. vPole does not retry this failure. Change the configuration',
  )
  await expect(page.getByRole('button', { name: 'Retry now' })).toHaveCount(0)
})

test('a viewer sees the retry but cannot start it', async ({ page, api }) => {
  world(api, 'Viewer')
  await page.goto('/postgres/pg-orders')
  await expect(page.getByText('The last attempt failed: TargetUnavailable.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Retry now' })).toHaveCount(0)
})
