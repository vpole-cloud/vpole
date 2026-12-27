// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { FakePoleApi } from './support/fakePoleApi'
import {
  desktop,
  expectFitsViewport,
  expectReadableText,
  expectSelectedSectionVisible,
  mobile,
  namesSection,
  useTheme,
} from './support/layout'
import { expectReasonInQuestion, refused } from './support/refusals'
import { resourceGroup, serviceChange, serviceWorkspace, webService } from './support/resources'
import {
  buildConfiguration,
  buildJob,
  buildLog,
  gitConnection,
  offeredRepository,
  repositoryAnalysis,
  sourceRepository,
} from './support/sourceBuilds'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

const dockerfile = [
  'FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build',
  'WORKDIR /src',
  'COPY . .',
  'RUN dotnet publish src/Payments.Gateway/Payments.Gateway.csproj -c Release -o /app/publish --no-restore',
  'FROM mcr.microsoft.com/dotnet/aspnet:10.0',
  'COPY --from=build /app/publish /app',
  'ENTRYPOINT ["dotnet", "/app/Payments.Gateway.dll"]',
].join('\n')

const group = resourceGroup('group-apps', { name: 'Applications' })
const service = webService('svc', group, { name: 'payments-gateway' })
const repository = sourceRepository({
  repositoryFullName: 'example-organisation/' + 'payments-'.repeat(4) + 'gateway',
  branch: 'release/' + '2026-11-'.repeat(3) + 'hotfix',
})
const configuration = buildConfiguration(service, repository, { recipe: { dockerfile } })
const job = (id: string, state: Record<string, unknown>) =>
  buildJob(id, configuration, repository, {
    imageReference: `registry.example.com/${'tenant-a/'.repeat(3)}payments-gateway@sha256:${'d'.repeat(64)}`,
    ...state,
  })
const failed = job('build-failed', {
  status: 'failed',
  imageReference: null,
  imageDigest: null,
  releaseId: null,
  failureCode: 'BuildKitBuildRejected',
  failureMessage: 'The Dockerfile step RUN dotnet publish failed: project file not found. '.repeat(
    2,
  ),
})
const succeeded = job('build-ok', {})

const world = (api: FakePoleApi) => {
  memberOf(api, alpha)
  serviceWorkspace(api, group, [service])
  api.json('GET', '/api/v1/source-repositories', [repository])
  api.json('GET', '/api/v1/source-build-configurations', [configuration])
  api.on('GET', '/api/v1/source-build-jobs', (request) => ({
    body: pageOf(request, [failed, succeeded]),
  }))
  for (const item of [failed, succeeded])
    api.json('GET', `/api/v1/source-build-jobs/${item.id}`, item)
  api.json('GET', '/api/v1/git-provider-connections', [gitConnection])
  api.json('GET', `/api/v1/git-provider-connections/${repository.connectionId}/repositories`, {
    items: [offeredRepository(repository)],
    page: 1,
    pageSize: 100,
    hasMore: false,
  })
  const offered = `/api/v1/git-provider-connections/${repository.connectionId}/repositories/${repository.externalRepositoryId}`
  api.json('GET', `${offered}/branches`, {
    items: [{ name: 'main', commitSha: 'a'.repeat(40), isProtected: true }],
    page: 1,
    pageSize: 100,
    hasMore: false,
  })
  api.json('POST', `${offered}/analysis`, repositoryAnalysis(repository, 'main'))
  api.on('GET', '/api/v1/search', (request) => ({
    body: pageOf(request, [
      {
        resourceTypeId: 'pole/web-service',
        sourceType: 'WebService',
        sourceId: service.id,
        title: service.name,
        resourceGroupId: group.id,
        resourceGroupName: group.name,
        operationalStatus: { status: 'Applied', failureCode: null },
      },
    ]),
  }))
  api.json(
    'GET',
    `/api/v1/source-build-jobs/${failed.id}/logs`,
    buildLog(failed, [
      'Step 4/7 : RUN dotnet publish src/Payments.Gateway/Payments.Gateway.csproj -c Release',
      `MSBUILD : error MSB1009: Project file does not exist. Switch: ${'src/'.repeat(12)}Payments.Gateway.csproj`,
    ]),
  )
}

const section = (name: string) => `/web-services/${service.id}/${name}`

for (const [old, current, heading] of [
  ['builds', 'deployments', 'Create the service'],
  ['releases', 'deployments', 'Create the service'],
  ['operations', 'deployments', 'Create the service'],
  ['dependencies', 'connections', 'Application dependencies'],
  ['domains', 'configuration', 'Domains and hostnames'],
] as const)
  test(`the old address /${old} opens ${current}, also after Reload, and Back leaves it`, async ({
    page,
    api,
  }) => {
    world(api)
    await page.goto('/web-services')
    await expect(page.getByTestId(`resource-row-${service.id}`)).toBeVisible()
    await page.goto(section(old))

    await expect(page).toHaveURL(section(current))
    await expect(page.getByRole('heading', { name: heading })).toBeVisible()
    await page.reload()
    await expect(page).toHaveURL(section(current))
    await expect(page.getByRole('heading', { name: heading })).toBeVisible()
    await page.goBack()
    await expect(page).toHaveURL('/web-services')
  })

test('an old address of a build opens its deployment with the log, and Back leaves it', async ({
  page,
  api,
}) => {
  world(api)
  const linked = job('0123456789abcdef01234567', {})
  const change = serviceChange(service, { id: linked.id, action: 'SourceBuild' })
  api.json('GET', `/api/v1/web-services/${service.id}/changes/${linked.id}`, {
    change: {
      ...change,
      commit: { sha: linked.commitSha, title: 'Accept refunds' },
      build: {
        id: linked.id,
        sourceRepositoryId: repository.id,
        branch: repository.branch,
        progress: 'Built',
        phase: null,
        createdAtUtc: linked.createdAtUtc,
        startedAtUtc: linked.createdAtUtc,
        finishedAtUtc: linked.createdAtUtc,
      },
    },
    buildsIncluded: true,
    externalSource: null,
    externalBuildUrl: null,
    variableCount: 0,
    portCount: 1,
    deploymentId: service.placement.deploymentId,
    deploymentGeneration: 1,
    traceId: null,
    correlationId: null,
  })
  api.json('GET', `/api/v1/source-build-jobs/${linked.id}`, linked)
  api.json('GET', `/api/v1/source-build-jobs/${linked.id}/logs`, buildLog(linked, ['Step 1/7']))

  await page.goto('/web-services')
  await expect(page.getByTestId(`resource-row-${service.id}`)).toBeVisible()
  await page.goto(`${section('builds')}#build-${linked.id}`)

  await expect(page).toHaveURL(`${section('deployments')}/${linked.id}`)
  await expect(page.getByRole('heading', { name: 'Accept refunds' })).toBeVisible()
  await expect(page.getByText('Step 1/7')).toBeVisible()
  await page.goBack()
  await expect(page).toHaveURL('/web-services')
})

test.describe('every source build screen fits desktop and phone', () => {
  const screens: Record<
    string,
    { url: string; ready: string; open?: (page: Page) => Promise<void> }
  > = {
    'Git create form': {
      url: '/web-services',
      ready: 'What will be created',
      open: async (page) => {
        await expect(page.getByTestId(`resource-row-${service.id}`)).toBeVisible()
        await page.getByRole('main').getByRole('link', { name: 'New service' }).click()
        await page.getByRole('radio', { name: 'Git repository' }).check()
        await page
          .getByRole('combobox', { name: 'Repository' })
          .selectOption(repository.repositoryFullName)
        await expect(page.getByText('vPole found 2 ways')).toBeVisible()
      },
    },
    builds: { url: section('deployments'), ready: 'Create the service' },
    dockerfile: {
      url: section('configuration'),
      ready: 'Unused build configuration',
      open: (page) => page.locator('summary', { hasText: 'Dockerfile' }).click(),
    },
    'global search': {
      url: '/web-services',
      ready: 'payments-gateway',
      open: async (page) => {
        await page.getByRole('button', { name: 'Search and commands' }).click()
        await page.getByRole('combobox', { name: 'Find a resource or action' }).fill('payments')
        await expect(page.getByRole('option', { name: /payments-gateway/ }).first()).toBeVisible()
      },
    },
    commands: {
      url: section('overview'),
      ready: 'payments-gateway',
      open: async (page) => {
        await expect(page.getByRole('heading', { name: service.name, level: 1 })).toBeVisible()
        await page.keyboard.press('Control+k')
        await expect(page.getByRole('option', { name: 'Copy service link' })).toBeVisible()
      },
    },
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, screen] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api }) => {
        await useTheme(page, theme)
        world(api)

        await page.goto(screen.url)
        await screen.open?.(page)
        await expect(page.getByRole('main').getByText(screen.ready).first()).toBeVisible()

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
          // The search palette is a dialog outside the main region.
          const dialog = page.getByRole('dialog').filter({ visible: true })
          if (await dialog.count()) await expectReadableText(dialog)
          if (namesSection(screen.url)) await expectSelectedSectionVisible(page)
        }
      })
})

test('a refused removal of the source is explained in the question', async ({ page, api }) => {
  world(api)
  api.on(
    'DELETE',
    `/api/v1/source-build-configurations/${configuration.id}`,
    refused('A build of this configuration still runs.'),
  )
  await page.goto(section('configuration'))
  await expectReasonInQuestion(page, {
    open: () => page.getByRole('button', { name: 'Remove build configuration' }).click(),
    confirm: 'Remove build configuration',
    reason: 'A build of this configuration still runs.',
  })
})
