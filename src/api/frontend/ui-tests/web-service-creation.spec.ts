// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableComputeProfile,
  resourceGroup,
  serviceWorkspace,
  webService,
} from './support/resources'
import {
  buildConfiguration,
  buildJob,
  gitConnection,
  offeredRepository,
  repositoryAnalysis,
  sourceRepository,
} from './support/sourceBuilds'
import { openCluster } from '../src/test/cluster'
import { accessFor } from '../src/test/permissionCatalog'
import { ada, alpha, groupMemberOf, memberOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

const group = resourceGroup('group-apps', { name: 'Applications' })
const service = webService('svc-new', group, { name: 'storefront' })
const repository = sourceRepository({
  technicalName: 'storefront',
  repositoryFullName: 'example-org/storefront',
  repositoryUrl: 'https://github.com/example-org/storefront',
})
const configuration = buildConfiguration(service, repository, {
  recipe: { dockerfile: 'FROM scratch' },
})
const job = buildJob('c'.repeat(24), configuration, repository)
const git = `/api/v1/git-provider-connections/${gitConnection.id}/repositories`
const ofRepository = `${git}/${repository.externalRepositoryId}`
const analysis = `${ofRepository}/analysis`
const links = `${ofRepository}/links`
const configurations = '/api/v1/source-build-configurations'
const builds = `${configurations}/${configuration.id}/builds`
const newService = `/web-services/new?group=${group.id}`

/** A tenant with one group and a GitHub account with one repository, which `connected` says it uses. */
const world = (api: FakePoleApi, { connected = false } = {}) => {
  memberOf(api, alpha)
  serviceWorkspace(api, group, [service])
  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  api.json('GET', '/api/v1/git-provider-connections', [gitConnection])
  api.json('GET', '/api/v1/source-repositories', connected ? [repository] : [])
  api.json('GET', configurations, [])
  api.json('GET', git, {
    items: [offeredRepository(repository)],
    page: 1,
    pageSize: 100,
    hasMore: false,
  })
  api.json('GET', `${ofRepository}/branches`, {
    items: ['main', 'next'].map((name) => ({
      name,
      commitSha: 'a'.repeat(40),
      isProtected: false,
    })),
    page: 1,
    pageSize: 100,
    hasMore: false,
  })
  api.on('POST', analysis, ({ body }) => ({
    body: repositoryAnalysis(repository, (body as { branch: string }).branch),
  }))
}
/** The server accepts every step; the next reads have what it accepted. */
const accepts = (api: FakePoleApi) => {
  api.on('POST', links, () => {
    api.json('GET', '/api/v1/source-repositories', [repository])
    return { status: 201, body: repository }
  })
  api.on('POST', '/api/v1/web-services', () => ({
    status: 202,
    body: { id: service.id, placement: service.placement },
  }))
  api.on('POST', configurations, ({ body }) => {
    const { technicalName, recipe } = body as typeof configuration
    const accepted = { ...configuration, technicalName, recipe }
    api.json('GET', configurations, [accepted])
    return { status: 201, body: accepted }
  })
  api.on('POST', builds, () => ({ status: 202, body: job }))
}
const chooseRepository = async (page: Page) => {
  await page.getByRole('radio', { name: 'Git repository' }).check()
  await page.getByRole('combobox', { name: 'Repository' }).selectOption('example-org/storefront')
  await expect(page.getByText('vPole found 2 ways to build this branch.')).toBeVisible()
  await page.getByRole('radio', { name: 'Storefront.Web' }).check()
}
const create = (page: Page) => page.getByRole('button', { name: 'Create and build' })
const posts = (api: FakePoleApi, path: string) => api.requestsTo('POST', path)

for (const theme of ['light', 'dark'] as const)
  test(`the page fits a phone and is readable, ${theme}`, async ({ page, api }) => {
    world(api)
    await useTheme(page, theme)
    await page.setViewportSize(mobile)
    await page.goto(newService)
    await chooseRepository(page)
    await page.locator('summary', { hasText: 'Dockerfile' }).click()
    await page.getByText('More settings').click()
    await expect(page.getByLabel('Service port')).toBeVisible()
    await expectFitsViewport(page)
    await expectReadableText(page.getByRole('main'))
  })

test('a worker is created without a port and without a check', async ({ page, api }) => {
  world(api)
  accepts(api)
  await page.goto(newService)
  await page.getByLabel('Registry').fill('docker.io')
  await page.getByLabel('Image', { exact: true }).fill('example/mail-worker')
  await page.getByLabel('Name', { exact: true }).fill('mail-worker')
  await page.getByRole('radio', { name: 'Works in the background' }).check()
  await expect(page.getByLabel('Application port')).toHaveCount(0)
  await page.getByText('More settings').click()
  await page.getByLabel('Arguments').fill('work\n--queue=mail')
  await page.getByLabel('User ID').fill('1000')
  await page.getByRole('button', { name: 'Create service' }).click()
  await expect(page).toHaveURL(`/web-services/${service.id}`)
  const [sent] = posts(api, '/api/v1/web-services')
  expect(sent.body).toMatchObject({
    exposure: 'Private',
    spec: {
      config: { portMappings: [] },
      args: ['work', '--queue=mail'],
      userId: 1000,
    },
  })
  const { probes } = (sent.body as { spec: { probes: Record<string, unknown> } }).spec
  expect(Object.values(probes).filter(Boolean)).toEqual([])
})

test('a service from an image needs a name and an image', async ({ page, api }) => {
  world(api)
  accepts(api)
  await page.goto(newService)
  await expect(page.getByLabel('Resource group')).toHaveValue(group.id)
  await expect(page.getByText('1 instance, Small profile, health check on /')).toBeVisible()
  await page.getByRole('button', { name: 'Create service' }).click()
  // The first field that needs the reader gets the focus.
  await expect(page.getByLabel('Registry')).toBeFocused()
  expect(posts(api, '/api/v1/web-services')).toEqual([])

  await page.getByLabel('Registry').fill('docker.io')
  await page.getByLabel('Image', { exact: true }).fill('library/nginx')
  await page.getByLabel('Name', { exact: true }).fill('storefront')
  await page.getByRole('button', { name: 'Create service' }).click()
  await expect(page).toHaveURL(`/web-services/${service.id}`)
  await expect(page.getByText('storefront is created and starts now.')).toBeVisible()
  expect(posts(api, '/api/v1/web-services')[0].body).toMatchObject({
    name: 'storefront',
    creationMode: 'Image',
    resourceGroup: group.name,
    exposure: 'Private',
    replicas: 1,
    placement: { isolationScope: 'default', computeProfile: 'small' },
    spec: {
      image: { server: 'docker.io', name: 'library/nginx', tag: 'latest' },
      internetAccess: false,
      probes: { readiness: { http: { path: '/', port: '8080' } } },
      config: { portMappings: [{ servicePort: 80, targetPort: '8080' }] },
    },
  })
  expect(posts(api, links)).toEqual([])
})

test('a repository becomes a service in one step, and the page says what it connects', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  await page.goto(newService)
  await chooseRepository(page)
  await expect(page.getByLabel('Name', { exact: true })).toHaveValue('storefront')
  await expect(
    page.getByText('This also connects example-org/storefront to the tenant.'),
  ).toBeVisible()
  await create(page).click()

  await expect(page).toHaveURL(`/web-services/${service.id}/deployments`)
  await expect(
    page.getByText('storefront is created, and its first build was started.'),
  ).toBeVisible()
  expect(posts(api, links).map(({ body }) => body)).toEqual([
    { branch: 'main', technicalName: 'storefront' },
  ])
  expect(posts(api, '/api/v1/web-services')[0].body).toMatchObject({
    creationMode: 'SourceBuild',
    spec: { image: null },
  })
  expect(posts(api, configurations)[0].body).toEqual({
    sourceRepositoryId: repository.id,
    webServiceId: service.id,
    technicalName: 'storefront',
    recipe: { dockerfile: 'FROM scratch AS web' },
  })
  expect(posts(api, builds)).toHaveLength(1)
})

test('a second attempt does not connect the repository again', async ({ page, api }) => {
  world(api)
  accepts(api)
  api.on('POST', '/api/v1/web-services', () => ({
    status: 400,
    body: {
      title: 'Validation failed',
      status: 400,
      errors: { 'Body.Name': ['Another service has this name.'] },
    },
  }))
  await page.goto(newService)
  await chooseRepository(page)
  await create(page).click()
  await expect(
    page.locator('.field-error', { hasText: 'Another service has this name.' }),
  ).toBeVisible()
  await expect(
    page.getByText('example-org/storefront is connected to the tenant now and stays connected.'),
  ).toBeVisible()
  await expect(page.getByText('This also connects')).toHaveCount(0)

  api.on('POST', '/api/v1/web-services', () => ({
    status: 202,
    body: { id: service.id, placement: service.placement },
  }))
  await page.getByLabel('Name', { exact: true }).fill('storefront-2')
  await create(page).click()
  await expect(page).toHaveURL(`/web-services/${service.id}/deployments`)
  expect(posts(api, links)).toHaveLength(1)
  expect(posts(api, configurations)[0].body).toMatchObject({ sourceRepositoryId: repository.id })
})

test('a quota refusal opens "More settings" and goes away with another number', async ({
  page,
  api,
}) => {
  world(api, { connected: true })
  accepts(api)
  api.on('POST', '/api/v1/web-services', () => ({
    status: 409,
    body: {
      title: 'Quota exceeded',
      status: 409,
      code: 'quotas.exceeded',
      quota: 'WorkloadInstances',
      limit: 1,
      requested: 2,
    },
  }))
  await page.goto(newService)
  await chooseRepository(page)
  await expect(page.getByLabel('Instances')).toHaveCount(0)
  await create(page).click()
  const refusal = page.getByText('This needs 2 instances. The tenant quota for instances is 1')
  // At the number, and beside the button, which can be far from it.
  await expect(page.locator('.field-error').and(refusal)).toBeVisible()
  await expect(page.getByRole('alert').filter({ has: refusal })).toBeVisible()
  // The service does not exist, so the form stays, and the refusal is about the number that was sent.
  await expect(page.getByRole('radio', { name: 'Storefront.Web' })).toBeChecked()
  await page.getByLabel('Instances').fill('3')
  await expect(refusal).toHaveCount(0)
  await expect(create(page)).toBeEnabled()
})

test('a creation that stopped halfway goes on without a second service', async ({ page, api }) => {
  world(api, { connected: true })
  accepts(api)
  api.on('POST', builds, () => ({ status: 503, body: { title: 'Try later.', status: 503 } }))
  await page.goto(newService)
  await chooseRepository(page)
  await create(page).click()
  await expect(page.getByRole('heading', { name: 'storefront is created' })).toBeVisible()
  await expect(page.getByText('It does not run yet')).toBeVisible()

  api.on('POST', builds, () => ({ status: 202, body: job }))
  await page.getByRole('button', { name: 'Try again' }).click()
  await expect(page).toHaveURL(`/web-services/${service.id}/deployments`)
  expect(posts(api, '/api/v1/web-services')).toHaveLength(1)
  expect(posts(api, configurations)).toHaveLength(1)
  expect(posts(api, links)).toEqual([])
})

test('an unknown result says that the repository is connected and is never sent again', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  api.on('POST', '/api/v1/web-services', () => ({
    status: 504,
    body: { title: 'No answer.', status: 504 },
  }))
  await page.goto(newService)
  await chooseRepository(page)
  await create(page).click()
  await expect(page.getByRole('heading', { name: 'Is storefront created?' })).toBeVisible()
  const stays = page.getByText(
    'example-org/storefront is connected to the tenant now and stays connected.',
  )
  await expect(stays).toBeVisible()
  await page.getByRole('button', { name: 'Look for the service' }).click()
  await expect(page.getByText('A matching service exists.')).toBeVisible()
  await expect(stays).toBeVisible()
  expect(posts(api, '/api/v1/web-services')).toHaveLength(1)
})

test('a creation that a change of the access interrupted is not sent again', async ({
  page,
  api,
  realtime,
}) => {
  world(api, { connected: true })
  accepts(api)
  let answer = () => {}
  const held = new Promise<void>((done) => (answer = done))
  api.on('POST', '/api/v1/web-services', async () => {
    await held
    return { status: 202, body: { id: service.id, placement: service.placement } }
  })
  const access = `/api/v1/tenants/${alpha.id}/access`
  const owner = accessFor(alpha.id, 'Owner')
  await realtime.enable()
  await page.goto(newService)
  await chooseRepository(page)
  await create(page).click()
  await expect.poll(() => posts(api, '/api/v1/web-services').length).toBe(1)

  api.json('GET', access, {
    ...owner,
    resourceGroups: {
      ...owner.resourceGroups,
      all: owner.resourceGroups.all.filter((id) => !id.startsWith('pole/source-builds.')),
    },
  })
  await realtime.change({ topic: 'tenant-access', resourceId: ada.subject })
  await expect(page.getByRole('heading', { name: 'Is storefront created?' })).toBeVisible()
  await expect(page.getByText('Your access changed')).toBeVisible()
  await expect(page.getByRole('button', { name: /^Create|^Look/ })).toHaveCount(0)

  // With the permission back, the page looks for the service and still sends no second request.
  api.json('GET', access, owner)
  await realtime.change({ topic: 'tenant-access', resourceId: ada.subject })
  await page.getByRole('button', { name: 'Look for the service' }).click()
  await expect(page.getByText('A matching service exists.')).toBeVisible()
  answer()
  expect(posts(api, '/api/v1/web-services')).toHaveLength(1)
  expect(posts(api, configurations)).toEqual([])
})

test('a Dockerfile that the page no longer shows is not used', async ({ page, api }) => {
  world(api, { connected: true })
  accepts(api)
  api.on('POST', analysis, () => ({ status: 502, body: { title: 'GitHub is away.', status: 502 } }))
  await page.goto(newService)
  await page.getByRole('radio', { name: 'Git repository' }).check()
  await page.getByRole('combobox', { name: 'Repository' }).selectOption('example-org/storefront')
  await page.getByRole('textbox', { name: 'Dockerfile' }).fill('FROM busybox')
  api.on('POST', analysis, () => ({ body: repositoryAnalysis(repository, 'main') }))
  await page.getByRole('button', { name: 'Try again' }).click()
  await expect(page.getByText('vPole found 2 ways')).toBeVisible()

  await create(page).click()
  await expect(page.getByText('Select how to build it.')).toBeVisible()
  expect(posts(api, '/api/v1/web-services')).toEqual([])
  await page.getByRole('radio', { name: 'Storefront.Web' }).check()
  await create(page).click()
  await expect(page).toHaveURL(`/web-services/${service.id}/deployments`)
  expect(posts(api, configurations)[0].body).toMatchObject({
    recipe: { dockerfile: 'FROM scratch AS web' },
  })
})

test('a repository is connected with the chosen branch and name', async ({ page, api }) => {
  world(api)
  accepts(api)
  await page.goto(newService)
  await chooseRepository(page)
  await page.getByLabel('Branch').selectOption('next')
  await page.getByRole('radio', { name: 'Storefront.Web' }).check()
  await page.getByText('More settings').click()
  await page.getByLabel('Repository technical name').fill('shop')
  await create(page).click()
  await expect
    .poll(() => posts(api, links).map(({ body }) => body))
    .toEqual([{ branch: 'next', technicalName: 'shop' }])
})

const fillImage = async (page: Page) => {
  await page.getByLabel('Registry').fill('docker.io')
  await page.getByLabel('Image', { exact: true }).fill('library/nginx')
  await page.getByLabel('Name', { exact: true }).fill('storefront')
}

test('a choice without a default opens "More settings" again and gets the focus', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  api.json('GET', '/api/v1/compute-profiles/available', [
    { ...availableComputeProfile, isDefault: false },
    {
      ...availableComputeProfile,
      id: 'large',
      technicalName: 'large',
      displayName: 'Large',
      isDefault: false,
    },
  ])
  await page.goto(newService)
  await fillImage(page)
  const profile = page.getByLabel('Compute profile')
  await expect(profile).toBeVisible()
  await page.getByText('More settings').click()
  await expect(profile).toHaveCount(0)

  await page.getByRole('button', { name: 'Create service' }).click()
  await expect(profile).toBeFocused()
  await expect(profile).toHaveAttribute('aria-invalid', 'true')
  expect(posts(api, '/api/v1/web-services')).toEqual([])
  await profile.selectOption('large')
  await page.getByRole('button', { name: 'Create service' }).click()
  await expect(page).toHaveURL(`/web-services/${service.id}`)
  expect(posts(api, '/api/v1/web-services')[0].body).toMatchObject({
    placement: { computeProfile: 'large' },
  })
})

test('nothing is created without a compute profile', async ({ page, api }) => {
  world(api)
  api.json('GET', '/api/v1/compute-profiles/available', [])
  await page.goto(newService)
  await expect(page.getByText('No compute profile is available for web services.')).toBeVisible()
  await expect(page.getByText('Not possible yet. See: Compute profile.')).toBeVisible()
  const button = page.getByRole('button', { name: 'Create service' })
  await expect(button).toBeDisabled()

  api.json('GET', '/api/v1/compute-profiles/available', [availableComputeProfile])
  await page.getByRole('button', { name: 'Refresh choices' }).click()
  await expect(button).toBeEnabled()
})

test('only a public service is refused when the cluster has no public access', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  api.json('GET', '/api/v1/cluster', { ...openCluster, publicAccess: false })
  await page.goto(newService)
  await fillImage(page)
  const refusal = page.getByText('The cluster has no public access.')
  await expect(refusal).toHaveCount(0)
  await page.getByLabel('Who can open it').selectOption('Public')
  await expect(refusal).toBeVisible()
  await page.getByRole('button', { name: 'Create service' }).click()
  await expect(page.getByLabel('Who can open it')).toBeFocused()
  expect(posts(api, '/api/v1/web-services')).toEqual([])

  await page.getByLabel('Who can open it').selectOption('Private')
  await expect(refusal).toHaveCount(0)
  await page.getByRole('button', { name: 'Create service' }).click()
  await expect(page).toHaveURL(`/web-services/${service.id}`)
})

test('a branch without a known way to build needs a Dockerfile from the reader', async ({
  page,
  api,
}) => {
  world(api, { connected: true })
  accepts(api)
  api.on('POST', analysis, ({ body }) => ({
    body: {
      ...repositoryAnalysis(repository, (body as { branch: string }).branch),
      candidates: [],
    },
  }))
  await page.goto(newService)
  await page.getByRole('radio', { name: 'Git repository' }).check()
  await page.getByRole('combobox', { name: 'Repository' }).selectOption('example-org/storefront')
  await expect(page.getByText('vPole found no Dockerfile')).toBeVisible()
  await create(page).click()
  await expect(page.getByText('Write a Dockerfile.')).toBeVisible()
  await page.getByRole('textbox', { name: 'Dockerfile' }).fill('FROM busybox')
  await create(page).click()
  await expect(page).toHaveURL(`/web-services/${service.id}/deployments`)
  expect(posts(api, configurations)[0].body).toMatchObject({
    recipe: { dockerfile: 'FROM busybox' },
  })
})

test('each branch is looked at once, and a failed look is repeated only by the reader', async ({
  page,
  api,
}) => {
  world(api)
  api.on('POST', analysis, () => ({ status: 502, body: { title: 'GitHub is away.', status: 502 } }))
  await page.goto(newService)
  await page.getByRole('radio', { name: 'Git repository' }).check()
  await page.getByRole('combobox', { name: 'Repository' }).selectOption('example-org/storefront')
  await expect(page.getByText('vPole could not look into this branch.')).toBeVisible()
  expect(posts(api, analysis)).toHaveLength(1)

  api.on('POST', analysis, ({ body }) => ({
    body: repositoryAnalysis(repository, (body as { branch: string }).branch),
  }))
  await page.getByRole('button', { name: 'Try again' }).click()
  await expect(page.getByText('vPole found 2 ways')).toBeVisible()
  await page.getByLabel('Branch').selectOption('next')
  await expect.poll(() => posts(api, analysis).at(-1)?.body).toEqual({ branch: 'next' })
  await expect(page.getByText('vPole found 2 ways')).toBeVisible()
  expect(posts(api, analysis)).toHaveLength(3)
})

test('a member of a group builds only from repositories that the tenant already uses', async ({
  page,
  api,
}) => {
  world(api, { connected: true })
  groupMemberOf(api, alpha, { [group.id]: 'Member' })
  await page.goto(newService)
  // The repositories belong to the whole tenant, so there is no choice that the server would refuse.
  await expect(page.getByLabel('Registry')).toBeVisible()
  await expect(page.getByRole('radio', { name: 'Git repository' })).toHaveCount(0)
  expect(api.requestsTo('GET', '/api/v1/source-repositories')).toEqual([])
})
