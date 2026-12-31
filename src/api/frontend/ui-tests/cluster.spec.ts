// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { readyCluster, unreachableCluster } from '../src/test/platformCluster'
import type { FakePoleApi } from './support/fakePoleApi'
import { expect, test } from './support/fixtures'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectTextInsideViewport,
  mobile,
  useTheme,
} from './support/layout'
import { deploymentTarget, storageProfile } from './support/resources'
import { ada } from './support/world'

const clusters = '/api/v1/platform/deployment-targets'
const administrator = { ...ada, roles: ['pole-platform-admin'] }
type Shown = Pick<
  typeof readyCluster,
  'health' | 'capabilities' | 'workloadConfiguration' | 'networkPolicy'
>
/** Everything that the server sends about a cluster, also what the console does not read. */
const asSent = (cluster: Shown) => ({
  ...deploymentTarget,
  health: cluster.health,
  capabilities: { ...cluster.capabilities, observedAtUtc: '2026-11-01T09:00:00Z' },
  workloadConfiguration: { revision: 1, ...cluster.workloadConfiguration },
  networkPolicy: { ...deploymentTarget.networkPolicy, ...cluster.networkPolicy },
})
const connected = asSent({
  ...readyCluster,
  workloadConfiguration: {
    ingress: null,
    networkSources: { entries: {} },
    networkDestinations: { entries: {} },
  },
  networkPolicy: {
    ...readyCluster.networkPolicy,
    enforcement: 'Unknown',
    readiness: 'EnforcementRequired',
    reason: 'EnforcementNotEstablished',
  },
})
const world = (api: FakePoleApi, shown: ReturnType<typeof asSent>[]) => {
  api.json('GET', '/api/v1/tenants', [])
  api.json('GET', clusters, shown)
  api.json('GET', '/api/v1/platform/storage/profiles', [storageProfile])
  api.json('GET', '/api/v1/platform/storage/storage-classes', [])
}
const main = (page: Page) => page.getByRole('main')

test('a new cluster is connected and its isolation answered, with nothing chosen in advance', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  world(api, [])
  await page.goto('/')
  await main(page).getByRole('link', { name: 'Connect the cluster' }).click()
  await expect(main(page).getByRole('radio', { checked: true })).toHaveCount(0)
  await main(page)
    .getByRole('radio', { name: /^Somewhere else, I have a kubeconfig/ })
    .check()
  const kubeconfig = 'apiVersion: v1\nkind: Config\nusers: []\n'
  await main(page).getByLabel('Kubeconfig', { exact: true }).focus()
  await page.evaluate((text) => {
    const clipboardData = new DataTransfer()
    clipboardData.setData('text/plain', text)
    document.activeElement!.dispatchEvent(
      new ClipboardEvent('paste', { clipboardData, bubbles: true, cancelable: true }),
    )
  }, kubeconfig)
  await expect(main(page)).not.toContainText('kind: Config')

  api.json('POST', clusters, connected, 201)
  api.json('GET', clusters, [connected])
  await main(page).getByRole('button', { name: 'Check and connect' }).click()
  await expect(page).toHaveURL('/admin/cluster')
  expect(api.requestsTo('POST', clusters)[0].body).toMatchObject({
    connection: { kind: 'Kubeconfig', kubeconfig },
  })
  await expect(main(page)).toContainText('Nobody has confirmed')

  await page.goto('/admin/cluster/network-isolation')
  await expect(main(page).getByRole('radio', { checked: true })).toHaveCount(0)
  await main(page)
    .getByRole('radio', { name: /^Yes, I checked it/ })
    .check()
  api.json('PUT', `${clusters}/target-1/network-policy`, asSent(readyCluster))
  api.json('GET', clusters, [asSent(readyCluster)])
  await main(page).getByRole('button', { name: 'Save' }).click()
  await expect(page).toHaveURL('/admin/cluster')
  await expect(main(page)).toContainText('Confirmed')
  for (const { headers } of api.requests) expect(headers['x-pole-tenant-id']).toBeUndefined()
})

for (const theme of ['light', 'dark'] as const)
  test(`the pages of the cluster fit desktop and phone in the ${theme} theme`, async ({
    page,
    api,
    signIn,
  }) => {
    await signIn(administrator)
    await useTheme(page, theme)
    const pages: [state: ReturnType<typeof asSent>[], address: string, shown: string][] = [
      [[], '', 'No cluster is connected'],
      [[], '/connect', 'Where is the cluster?'],
      [[asSent(readyCluster)], '', 'Last check passed'],
      [[asSent(unreachableCluster)], '', 'Last check failed'],
      [[asSent(readyCluster)], '/credentials', 'How does vPole connect?'],
      [[asSent(readyCluster)], '/network-isolation', 'Do the rules apply before a new pod starts?'],
      [[asSent(readyCluster)], '/public-addresses', 'DNS records'],
    ]
    for (const [state, address, shown] of pages) {
      world(api, state)
      await page.goto(`/admin/cluster${address}`)
      await expect(main(page)).toContainText(shown)
      const details = main(page).getByText('Connection details', { exact: true })
      if (await details.count()) await details.click()
      for (const viewport of [desktop, mobile]) {
        await page.setViewportSize(viewport)
        await expectFitsViewport(page)
        await expectTextInsideViewport(main(page).getByRole('heading'))
        await expectReadableText(main(page))
      }
    }
  })
