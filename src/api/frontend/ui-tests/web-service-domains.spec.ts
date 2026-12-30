// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { openCluster, pausedCluster } from '../src/test/cluster'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { expectReasonInQuestion } from './support/refusals'
import {
  availableComputeProfile,
  domainZone,
  listedZone,
  hostnameBinding,
  resourceGroup,
  serviceChange,
  serviceWorkspace,
  webService,
} from './support/resources'
import { ada, alpha, groupMemberOf, memberOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

const group = resourceGroup('group-apps', { name: 'Applications' })
const base = webService('svc-checkout', group)
const checkout = {
  ...base,
  name: 'checkout',
  exposure: { ...base.exposure, mode: 'Public' },
}
const zone = { ...domainZone, id: 'zone-shop', domain: 'shop.example.com' }
const generated = {
  ...hostnameBinding(checkout, checkout.placement),
  id: 'address-generated',
  hostname: 'checkout-7f3a.apps.example.com',
  kind: 'generated',
  technicalName: null as string | null,
  gitOps: null as object | null,
}
const own = {
  ...generated,
  id: 'address-own',
  tenantDomainZoneId: zone.id,
  relativeName: 'www',
  hostname: 'www.shop.example.com',
  kind: 'custom',
  technicalName: 'www-shop',
}
const declaration = {
  sourceId: 'source',
  sourceUrl: 'https://github.com/example-org/declarations',
  blocker: null,
  pendingRemoval: false,
  configurationApplied: true,
}
const service = `/api/v1/web-services/${checkout.id}`
const written = `/api/v1/web-services/${checkout.name}`
const list = `${service}/hostnames`
const changes = '/api/v1/web-services/checkout/hostnames'
const settingsPage = `/web-services/${checkout.id}/configuration`

const world = (
  api: FakePoleApi,
  {
    open = checkout as object,
    addresses = [generated, own] as object[],
    zones = [zone] as object[],
    tenant = alpha,
  } = {},
) => {
  memberOf(api, tenant)
  serviceWorkspace(api, group, [open as typeof checkout])
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json(
    'GET',
    '/api/v1/domain-zones',
    zones.map((item) => listedZone(item)),
  )
  api.json('GET', list, addresses)
}
/** Accepts an address as the server does: it comes with a new release, which rolls out. */
const accepts = (api: FakePoleApi, before: object[] = [generated, own]) =>
  api.on('POST', changes, ({ body }) => {
    const { relativeName, technicalName } = body as Record<string, string>
    const placement = { ...checkout.placement, desiredGeneration: 2, status: 'Reconciling' }
    const rolling = { ...checkout, activeRevision: 2, placement }
    const added = {
      ...own,
      id: 'address-new',
      relativeName,
      technicalName,
      hostname: `${relativeName}.${zone.domain}`,
      createdAtUtc: '2026-11-02T10:00:00Z',
    }
    api.json('GET', list, [...before, added])
    api.json('GET', service, rolling)
    const [release, previous] = [serviceChange(rolling), serviceChange(checkout)]
    api.json('GET', `${service}/changes`, {
      items: [
        {
          ...release,
          release: {
            ...release.release,
            outcome: 'Pending',
            requestedAtUtc: '2026-11-02T10:00:00.004Z',
            completedAtUtc: null,
          },
        },
        previous,
      ],
      nextCursor: null,
      buildsIncluded: true,
    })
    return { status: 202, body: placement }
  })
const domains = (page: Page) => page.getByRole('region', { name: 'Domains' })
const row = (page: Page, hostname: string) =>
  domains(page).getByRole('listitem').filter({ hasText: hostname })
const addButton = (page: Page) => domains(page).getByRole('button', { name: 'Add an address' })
const newAddress = (page: Page) => page.getByRole('group', { name: 'New address' })
const nameField = (page: Page) => newAddress(page).getByLabel('Name', { exact: true })

for (const theme of ['light', 'dark'] as const)
  test(`the section fits a phone and is readable, ${theme}`, async ({ page, api }) => {
    world(api, { zones: [zone, { ...domainZone, id: 'zone-long' }] })
    await useTheme(page, theme)
    await page.setViewportSize(mobile)
    await page.goto(settingsPage)
    await addButton(page).click()
    await nameField(page).fill('bad_name')
    await newAddress(page).getByLabel('Zone').selectOption(domainZone.domain)
    await expect(newAddress(page).getByText('Use letters, digits and hyphens')).toBeVisible()
    await expectFitsViewport(page)
    await expectReadableText(domains(page))
  })

test('an address is added with the keyboard, and shows that it is not ready yet', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  await page.goto(settingsPage)
  await expect(row(page, generated.hostname)).toContainText('Set up')
  // A change that is not saved stays out of it.
  await page.getByLabel('Tag').fill('next')
  await addButton(page).press('Enter')
  await expect(nameField(page)).toBeFocused()
  await page.keyboard.type('Pay')
  await expect(newAddress(page)).toContainText('The address will be https://pay.shop.example.com')
  await expect(newAddress(page).getByLabel('Technical name')).toHaveValue('pay-shop-example-com')
  await page.keyboard.press('Enter')

  await expect(
    page.getByText('pay.shop.example.com is added to checkout and rolls out now.'),
  ).toBeVisible()
  expect(api.requestsTo('POST', changes).map(({ body }) => body)).toEqual([
    {
      tenantDomainZoneId: zone.id,
      relativeName: 'pay',
      technicalName: 'pay-shop-example-com',
    },
  ])
  await expect(newAddress(page)).toHaveCount(0)
  await expect(addButton(page)).toBeFocused()
  // The earlier ones still work.
  await expect(row(page, 'pay.shop.example.com')).toContainText('Being set up')
  await expect(row(page, own.hostname)).toContainText('Set up')
  await expect(page.getByLabel('Tag')).toHaveValue('next')
  expect(api.requestsTo('PUT', written)).toEqual([])
})

test('an incomplete address is not sent and says at each field what is missing', async ({
  page,
  api,
}) => {
  world(api, { zones: [zone, { ...zone, id: 'zone-other', domain: 'other.example.com' }] })
  await page.goto(settingsPage)
  await addButton(page).click()
  await newAddress(page).getByRole('button', { name: 'Add address' }).click()
  await expect(newAddress(page).getByText('This cannot be empty.')).toBeVisible()
  await expect(newAddress(page).getByText('Choose a zone.')).toBeVisible()
  await expect(nameField(page)).toBeFocused()

  await nameField(page).fill('www')
  await newAddress(page).getByLabel('Zone').selectOption(zone.domain)
  await expect(newAddress(page)).toContainText('This service has this address already.')
  await nameField(page).press('Enter')
  expect(api.requestsTo('POST', changes)).toEqual([])
})

test('a refusal stands at the field that can change it and goes away with the change', async ({
  page,
  api,
}) => {
  world(api)
  const refuse = (code: string) =>
    api.on('POST', changes, () => ({
      status: 409,
      body: { title: 'Refused', status: 409, code, detail: 'foreign-private-canary' },
    }))
  refuse('domains.hostname.already-bound')
  await page.goto(settingsPage)
  await addButton(page).click()
  await nameField(page).fill('pay')
  await nameField(page).press('Enter')
  await expect(nameField(page)).toHaveAttribute('aria-invalid', 'true')
  await expect(newAddress(page)).toContainText('This address is taken already.')
  await expect(page.getByText('foreign-private-canary')).toHaveCount(0)

  refuse('domains.hostname.name-conflict')
  await nameField(page).fill('pay2')
  await expect(newAddress(page)).not.toContainText('taken already')
  await nameField(page).press('Enter')
  const technicalName = newAddress(page).getByLabel('Technical name')
  await expect(technicalName).toHaveAttribute('aria-invalid', 'true')
  accepts(api)
  await technicalName.fill('pay-two')
  await technicalName.press('Enter')
  await expect(row(page, 'pay2.shop.example.com')).toContainText('Technical name pay-two.')
})

test('a removal names what stays, and a refusal is explained in the question', async ({
  page,
  api,
}) => {
  world(api)
  const address = `${changes}/${own.id}`
  api.on('DELETE', address, () => ({
    status: 409,
    body: { title: 'Changed', status: 409, code: 'domains.hostname.delete.conflict' },
  }))
  await page.goto(settingsPage)
  // vPole made this one, so nobody can remove it.
  await expect(row(page, generated.hostname).getByRole('button')).toHaveCount(0)
  await expectReasonInQuestion(page, {
    open: () => page.getByRole('button', { name: `Remove ${own.hostname}` }).click(),
    confirm: 'Remove address',
    reason: 'The address changed at the same moment, so nothing was removed. Try again.',
  })
  const question = page.getByRole('dialog', { name: `Remove ${own.hostname}?` })
  await expect(question).toContainText('This address stops leading to checkout')
  await expect(question.getByRole('listitem')).toHaveText([generated.hostname])
  // It looks like every other question, although it opens inside a section of settings.
  expect((await question.boundingBox())!.width).toBeLessThan(700)

  api.on('DELETE', address, () => {
    api.json('GET', list, [generated])
    return { status: 202, body: checkout.placement }
  })
  await question.getByRole('button', { name: 'Remove address' }).click()
  await expect(page.getByText(`${own.hostname} is removed from checkout.`)).toBeVisible()
  await expect(row(page, own.hostname)).toHaveCount(0)
  await expect(addButton(page)).toBeFocused()
})

test('right after an address is added, no press on another one gets lost', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  api.on('DELETE', `${changes}/${own.id}`, () => ({ status: 202, body: checkout.placement }))
  await page.goto(settingsPage)
  await addButton(page).click()
  await nameField(page).fill('pay')
  // The page reads the service and the list again before it takes the next change.
  const reads = api.holdReads()
  await nameField(page).press('Enter')
  await expect(page.getByText('pay.shop.example.com is added to checkout')).toBeVisible()
  const remove = page.getByRole('button', { name: `Remove ${own.hostname}` })
  await expect(remove).toBeDisabled()
  reads.release()

  await remove.click()
  await page.getByRole('dialog').getByRole('button', { name: 'Remove address' }).click()
  await expect.poll(() => api.requestsTo('DELETE', `${changes}/${own.id}`).length).toBe(1)
})

for (const draft of ['with', 'without'] as const)
  test(`a removal that somebody else was faster with leaves no error behind, ${draft} a new address`, async ({
    page,
    api,
  }) => {
    world(api)
    api.on('DELETE', `${changes}/${own.id}`, () => {
      api.json('GET', list, [generated])
      return {
        status: 404,
        body: { title: 'Not found', status: 404, code: 'domains.hostname.not-found' },
      }
    })
    await page.goto(settingsPage)
    if (draft === 'with') {
      await addButton(page).click()
      await nameField(page).fill('pay')
    }
    await page.getByRole('button', { name: `Remove ${own.hostname}` }).click()
    await page.getByRole('dialog').getByRole('button', { name: 'Remove address' }).click()
    await expect(page.getByRole('dialog')).toHaveCount(0)
    await expect(page.getByText(`${own.hostname} is removed from checkout.`)).toBeVisible()
    if (draft === 'without') await addButton(page).click()
    await expect(nameField(page)).toHaveValue(draft === 'with' ? 'pay' : '')
    await expect(domains(page).getByRole('alert')).toHaveCount(0)

    // The next refusal of an address is shown again.
    await nameField(page).fill('pay')
    api.on('POST', changes, () => ({
      status: 409,
      body: { title: 'Taken', status: 409, code: 'domains.hostname.already-bound' },
    }))
    await nameField(page).press('Enter')
    await expect(nameField(page)).toHaveAttribute('aria-invalid', 'true')
  })

test('a new address goes away with the permission to add it', async ({ page, api, realtime }) => {
  world(api)
  await realtime.enable()
  await page.goto(settingsPage)
  await addButton(page).click()
  await nameField(page).fill('pay')
  const sections = page.getByTestId('section-links')
  await expect(sections).toContainText('unsaved changes')

  memberOf(api, { ...alpha, role: 'Viewer' })
  await realtime.change({ topic: 'tenant-access', resourceId: ada.subject })
  await expect(newAddress(page)).toHaveCount(0)
  await expect(addButton(page)).toHaveCount(0)
  await expect(row(page, own.hostname)).toBeVisible()
  await expect(sections).not.toContainText('unsaved changes')
})

for (const [what, path] of [
  ['zones', '/api/v1/domain-zones'],
  ['addresses', list],
] as const)
  test(`a failed read of the ${what} is shown and can be repeated`, async ({ page, api }) => {
    world(api)
    api.problem('GET', path, 503, { detail: 'Not now.' })
    await page.goto(settingsPage)
    const again = domains(page).getByRole('button', { name: 'Try again' })
    await expect(again).toBeVisible()
    world(api)
    await again.click()
    await expect(again).toHaveCount(0)
    await expect(row(page, own.hostname)).toBeVisible()
    await expect(addButton(page)).toBeEnabled()
  })

test('the question about the only address says that none stays', async ({ page, api }) => {
  world(api, { addresses: [own] })
  await page.goto(settingsPage)
  await page.getByRole('button', { name: `Remove ${own.hostname}` }).click()
  await expect(page.getByRole('dialog')).toContainText(
    'No other address stays, so nobody can open the service from the internet.',
  )
})

test('an address that somebody types can be discarded after the service became private', async ({
  page,
  api,
  realtime,
}) => {
  world(api, { addresses: [generated] })
  await realtime.enable()
  await page.goto(settingsPage)
  await addButton(page).click()
  await nameField(page).fill('pay')
  const configuration = page
    .getByTestId('section-links')
    .getByRole('link', { name: 'Configuration' })
  await expect(configuration).toContainText('unsaved changes')

  api.json('GET', service, { ...checkout, activeRevision: 2, exposure: base.exposure })
  await realtime.change({ topic: 'web-services', tenantId: alpha.id, resourceId: checkout.id })
  await expect(newAddress(page)).toContainText('Only connected resources can open this service.')
  await expect(newAddress(page).getByRole('button', { name: 'Add address' })).toBeDisabled()
  await expect(nameField(page)).toHaveValue('pay')
  await newAddress(page).getByRole('button', { name: 'Cancel' }).click()
  await expect(newAddress(page)).toHaveCount(0)
  await expect(domains(page)).toContainText('choose “Everyone on the internet” above and save.')
  await expect(configuration).not.toContainText('unsaved changes')
  expect(api.requestsTo('POST', changes)).toEqual([])
})

test('a private service with an added address says what to remove first', async ({ page, api }) => {
  world(api)
  api.on('PUT', written, () => ({
    status: 409,
    body: {
      title: 'A configured dependency is unavailable',
      status: 409,
      code: 'web-services.dependency-unavailable',
      reasonCode: 'CustomHostnamesRequirePublicExposure',
    },
  }))
  await page.goto(settingsPage)
  const access = page.getByLabel('Who can open it')
  await access.selectOption('Private')
  await page.getByRole('button', { name: 'Save and roll out' }).click()
  await expect(access).toHaveAttribute('aria-invalid', 'true')
  await expect(page.getByText('Remove them under Domains first.')).toBeVisible()
})

test('the addresses of others appear while somebody types', async ({ page, api, realtime }) => {
  world(api, { addresses: [generated] })
  await realtime.enable()
  await page.goto(settingsPage)
  await addButton(page).click()
  await nameField(page).fill('pay')
  api.json('GET', list, [generated, own])
  await realtime.change({ topic: 'domains', tenantId: alpha.id, resourceId: own.id })
  await expect(row(page, own.hostname)).toBeVisible()
  await expect(nameField(page)).toHaveValue('pay')
  await expect(nameField(page)).toBeFocused()
})

test('a service that waits for its first build gets an address, also while the cluster is paused', async ({
  page,
  api,
}) => {
  world(api, {
    open: {
      ...checkout,
      lifecycle: 'AwaitingFirstArtifact',
      spec: { ...checkout.spec, image: null },
      placement: { ...checkout.placement, status: 'Prepared', observedGeneration: 0 },
    },
    addresses: [generated],
  })
  // An existing service still gets an address when the cluster takes no new applications.
  api.json('GET', '/api/v1/cluster', pausedCluster)
  api.on('POST', changes, () => ({ status: 202, body: checkout.placement }))
  await page.goto(settingsPage)
  await expect(row(page, generated.hostname)).toContainText('Waits for the first build')
  await addButton(page).click()
  await nameField(page).fill('@')
  await nameField(page).press('Enter')
  await expect(
    page.getByText('shop.example.com belongs to checkout now. It starts to work after the first'),
  ).toBeVisible()
  expect(api.requestsTo('POST', changes)[0].body).toEqual({
    tenantDomainZoneId: zone.id,
    relativeName: '@',
    technicalName: 'shop-example-com',
  })
})

for (const [who, options] of [
  ['a reader', { tenant: { ...alpha, role: 'Viewer' as const } }],
  ['the owner of a service from Git', { open: { ...checkout, gitOps: declaration } }],
  ['the owner of a service without a source', { open: { ...checkout, lifecycle: 'Prepared' } }],
  ['the owner of a service in deletion', { open: { ...checkout, lifecycle: 'Deleting' } }],
] as const)
  test(`${who} sees the addresses and no action`, async ({ page, api }) => {
    world(api, options)
    await page.goto(settingsPage)
    await expect(row(page, own.hostname)).toContainText('Technical name www-shop.')
    await expect(domains(page).getByRole('button')).toHaveCount(0)
  })

test('an address from Git has no action on a service that is not from Git', async ({
  page,
  api,
}) => {
  world(api, { addresses: [generated, { ...own, gitOps: declaration }] })
  await page.goto(settingsPage)
  await expect(row(page, own.hostname)).toContainText('Managed by GitOps.')
  await expect(row(page, own.hostname).getByRole('button')).toHaveCount(0)
  await expect(addButton(page)).toBeEnabled()
})

test('without a zone the section leads to the reservation of one', async ({ page, api }) => {
  world(api, { zones: [{ ...zone, kind: 'generated' }], addresses: [generated] })
  await page.goto(settingsPage)
  await expect(domains(page)).toContainText('this tenant has none yet')
  await expect(addButton(page)).toHaveCount(0)
  await domains(page).getByRole('link', { name: 'Reserve a zone' }).click()
  await expect(page).toHaveURL('/domains/new')
})

test('a cluster without public access explains why no address can be added', async ({
  page,
  api,
}) => {
  world(api, { addresses: [] })
  api.json('GET', '/api/v1/cluster', { ...openCluster, publicAccess: false })
  await page.goto(settingsPage)
  await expect(domains(page)).toContainText('The cluster has no public access')
  await expect(domains(page)).toContainText('This service has no public address.')
  await expect(addButton(page)).toHaveCount(0)
})

test('a member of the group alone learns that the zones belong to the tenant', async ({
  page,
  api,
}) => {
  world(api)
  groupMemberOf(api, alpha, { [group.id]: 'Member' })
  await page.goto(settingsPage)
  await expect(domains(page)).toContainText('Your access does not include the domain zones')
  await expect(addButton(page)).toHaveCount(0)
  expect(api.requestsTo('GET', '/api/v1/domain-zones')).toEqual([])
  // The addresses are part of the service, so this member may remove one.
  await expect(page.getByRole('button', { name: `Remove ${own.hostname}` })).toBeEnabled()
})
