// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { openCluster, pausedCluster } from '../src/test/cluster'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableComputeProfile,
  availableDeploymentTarget,
  resourceGroup,
  serviceWorkspace,
} from './support/resources'
import { seaweedFSStorageProfile } from './support/seaweedfs'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

const forms = [
  { path: '/postgres/new', resource: 'PostgreSQL', create: 'Create database' },
  { path: '/redis/new', resource: 'Redis', create: 'Create Redis' },
  { path: '/seaweedfs/new', resource: 'SeaweedFS', create: 'Create SeaweedFS' },
]

const world = (api: FakePoleApi) => {
  memberOf(api, alpha)
  serviceWorkspace(api, resourceGroup('group-data', { name: 'Customer data' }), [])
  for (const list of ['postgres', 'redis-services', 'seaweedfs'])
    api.on('GET', `/api/v1/${list}`, (request) => ({ body: pageOf(request) }))
  api.json('GET', '/api/v1/deployment-targets/available', [availableDeploymentTarget])
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/postgres/supported-versions', { from: 15, to: 17 })
  api.json('GET', '/api/v1/seaweedfs/capacity', { storageGb: 1, workloadInstances: 4 })
}

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

for (const { path, resource, create } of forms)
  test(`the ${resource} form is turned off while new applications are paused`, async ({
    page,
    api,
  }) => {
    world(api)
    let paused = true
    api.on('GET', '/api/v1/cluster', () => ({ body: paused ? pausedCluster : openCluster }))
    api.on('GET', '/api/v1/deployment-targets/available', () => ({
      body: paused ? [] : [availableDeploymentTarget],
    }))
    api.json('GET', '/api/v1/storage-profiles', [seaweedFSStorageProfile])
    const main = page.getByRole('main')
    const notice = main.getByRole('alert').filter({ hasText: 'New applications are paused' })
    const submit = main.getByRole('button', { name: create })

    await page.goto(path)
    await expect(notice).toContainText('What already runs keeps running.')
    await expect(submit).toBeDisabled()
    await expect(main.getByLabel('Name', { exact: true })).toBeDisabled()
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      for (const theme of ['light', 'dark'] as const) {
        await useTheme(page, theme)
        await expectReadableText(notice)
      }
    }

    paused = false
    await notice.getByRole('button', { name: 'Check again' }).click()
    await expect(notice).toHaveCount(0)
    await expect(submit).toBeEnabled()
  })

for (const { path, resource, create } of forms)
  test(`the ${resource} form names a missing storage profile and nothing else`, async ({
    page,
    api,
  }) => {
    world(api)
    let failing = true
    let profiles: unknown[] = []
    api.on('GET', '/api/v1/storage-profiles', () =>
      failing
        ? {
            status: 503,
            headers: { 'Content-Type': 'application/problem+json' },
            body: { status: 503, title: 'The cluster did not answer.' },
          }
        : { body: profiles },
    )
    const main = page.getByRole('main')
    const missing = main.getByText(`No storage profile is available for ${resource}.`)
    const submit = main.getByRole('button', { name: create })
    const refresh = main.getByRole('button', { name: 'Refresh choices' })

    // A failed read says so, and does not claim that a profile is missing.
    await page.goto(path)
    await expect(main.getByText('Storage profiles could not be loaded.')).toBeVisible()
    await expect(missing).toHaveCount(0)

    failing = false
    await refresh.click()
    await expect(missing).toBeVisible()
    await expect(main.locator('.field-missing')).toHaveCount(1)
    await expect(main.locator('.field-error')).toHaveCount(0)
    await expect(main.getByText('Not possible yet. See: Storage profile.')).toBeVisible()
    await expect(main.getByLabel('Storage profile')).toHaveAccessibleDescription(
      /^No storage profile is available/,
    )
    await expect(submit).toBeDisabled()
    for (const viewport of [desktop, mobile]) {
      await page.setViewportSize(viewport)
      await expectFitsViewport(page)
      for (const theme of ['light', 'dark'] as const) {
        await useTheme(page, theme)
        await expectReadableText(main)
      }
    }

    profiles = [seaweedFSStorageProfile]
    await refresh.click()
    await expect(missing).toHaveCount(0)
    await expect(submit).toBeEnabled()
  })
