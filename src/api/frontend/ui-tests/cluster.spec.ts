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
  const kubeconfig = 'apiVersion: v1\nkind: Config\nusers: []\n'
  // The clipboard gets its text from a field with several lines. A browser joins the lines that are pasted
  // into a field with one line, so only a real paste shows that they stay.
  await main(page)
    .getByRole('radio', { name: /^Somewhere else, I have a service account token/ })
    .check()
  await main(page).getByLabel('Certificate of the API server').fill(kubeconfig)
  await page.keyboard.press('ControlOrMeta+a')
  await page.keyboard.press('ControlOrMeta+x')
  await main(page)
    .getByRole('radio', { name: /^Somewhere else, I have a kubeconfig/ })
    .check()
  const pasted = main(page).getByLabel('Kubeconfig', { exact: true })
  await pasted.focus()
  await page.keyboard.press('ControlOrMeta+v')
  await expect(pasted).toHaveAccessibleDescription(/ 3 lines\./)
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

test('a base domain in use is explained at its field, and the DNS records keep the saved one', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  world(api, [asSent(readyCluster)])
  api.problem('PUT', `${clusters}/target-1`, 409, {
    detail: 'The public base domain is in use.',
    code: 'deployment-targets.public-base-domain-referenced',
  })
  await page.goto('/admin/cluster/public-addresses')
  const domain = main(page).getByLabel('Base domain')
  await domain.fill('services.example.com')
  await main(page).getByLabel('Certificate issuer').fill('other-issuer')
  await main(page).getByRole('button', { name: 'Save' }).click()

  await expect(main(page).getByRole('alert')).toContainText('Nothing was saved')
  await expect(domain).toHaveAccessibleDescription(
    /Tenants already have addresses under apps\.example\.com/,
  )
  const records = main(page).getByRole('table', { name: 'DNS records' })
  await expect(records).toContainText('*.apps.example.com')
  await expect(records).not.toContainText('services.example.com')
  await expect(domain).toHaveValue('services.example.com')
  for (const viewport of [desktop, mobile]) {
    await page.setViewportSize(viewport)
    await expectFitsViewport(page)
    await expectReadableText(main(page))
  }
  await main(page).getByRole('button', { name: 'Use apps.example.com again' }).click()
  await expect(domain).toHaveValue('apps.example.com')
  await expect(main(page).getByLabel('Certificate issuer')).toHaveValue('other-issuer')
})

for (const theme of ['light', 'dark'] as const)
  test(`changes of two administrators are a question, not an overwrite, in the ${theme} theme`, async ({
    page,
    api,
    signIn,
  }) => {
    await signIn(administrator)
    await useTheme(page, theme)
    const conflict = (path: string) =>
      api.problem('PUT', `${clusters}/target-1${path}`, 409, {
        detail: 'Another revision is stored.',
        code: 'deployment-targets.revision-conflict',
      })
    const fits = async () => {
      for (const viewport of [desktop, mobile]) {
        await page.setViewportSize(viewport)
        await expectFitsViewport(page)
        await expectReadableText(main(page))
      }
      await page.setViewportSize(desktop)
    }
    const isolation = main(page).getByRole('radiogroup', {
      name: 'Does this cluster apply network policies?',
    })
    world(api, [connected])
    conflict('/network-policy')
    await page.goto('/admin/cluster/network-isolation')
    await isolation.getByRole('radio', { name: 'Yes, I checked it' }).check()
    const denied = {
      ...asSent({
        ...readyCluster,
        networkPolicy: {
          ...readyCluster.networkPolicy,
          enforcement: 'Unsupported',
          readiness: 'EnforcementRequired',
          reason: 'OperatorAttestedUnsupported',
        },
      }),
      revision: 6,
    }
    api.json('GET', clusters, [denied])
    const save = main(page).getByRole('button', { name: 'Save', exact: true })
    await save.click()
    await expect(main(page)).toContainText('Somebody saved “No” while you were deciding.')
    await save.click()
    const saved = main(page).getByRole('button', { name: 'Use the saved answer' })
    await expect(saved).toBeFocused()
    expect(api.requestsTo('PUT', `${clusters}/target-1/network-policy`)).toHaveLength(1)
    await fits()
    await saved.click()
    await expect(isolation.getByRole('radio', { name: 'No', exact: true })).toBeChecked()

    world(api, [asSent(readyCluster)])
    conflict('')
    await page.goto('/admin/cluster/public-addresses')
    await main(page).getByLabel('Base domain').fill('mine.example.com')
    await main(page).getByLabel('Namespace').fill('mine')
    const { ingress, networkSources } = readyCluster.workloadConfiguration
    const theirs = asSent({
      ...readyCluster,
      workloadConfiguration: {
        ...readyCluster.workloadConfiguration,
        ingress: { ...ingress!, publicBaseDomain: 'theirs.example.com' },
        networkSources: {
          entries: {
            ...networkSources.entries,
            'public-ingress': {
              kind: 'Pod',
              namespace: 'ingress-nginx',
              podLabels: { 'app.kubernetes.io/name': 'ingress-nginx' },
            },
          },
        },
      },
    })
    api.json('GET', clusters, [{ ...theirs, revision: 6 }])
    await save.click()
    await expect(main(page)).toContainText('to “theirs.example.com” while you edited it.')
    await expect(main(page)).toContainText(
      'to “ingress-nginx: app.kubernetes.io/name=ingress-nginx”',
    )
    await fits()
  })

test('the commands that decide about the isolation are visible without scrolling', async ({
  page,
  api,
  signIn,
}) => {
  await signIn(administrator)
  world(api, [asSent(readyCluster)])
  await page.setViewportSize(desktop)
  await page.goto('/guide/network-isolation')
  const blocks = main(page).locator('pre')
  await expect(blocks).toHaveCount(7)
  for (const block of await blocks.all())
    expect(await block.evaluate((box) => box.scrollWidth - box.clientWidth)).toBe(0)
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
