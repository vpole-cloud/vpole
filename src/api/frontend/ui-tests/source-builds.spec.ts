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
import { resourceGroup, serviceRelease, serviceWorkspace, webService } from './support/resources'
import {
  buildConfiguration,
  buildJob,
  buildLog,
  gitConnection,
  offeredRepository,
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
  failureCode: 'BuildFailed',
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

test('a build linked from a release opens its log, also when Builds was already visited', async ({
  page,
  api,
}) => {
  world(api)
  const linked = job('0123456789abcdef01234567', {})
  const release = serviceRelease(service)
  api.on('GET', `/api/v1/web-services/${service.id}/releases`, (request) => ({
    body: {
      activeRevision: service.activeRevision,
      releases: pageOf(request, [
        { ...release, provenance: { ...release.provenance, buildJobId: linked.id } },
      ]),
    },
  }))
  api.json('GET', `/api/v1/source-build-jobs/${linked.id}`, linked)
  api.json('GET', `/api/v1/source-build-jobs/${linked.id}/logs`, buildLog(linked, ['Step 1/7']))

  await page.goto(section('builds'))
  await expect(page.getByText('BuildFailed').first()).toBeVisible()
  await page.getByRole('tab', { name: 'Releases' }).click()
  await page.getByRole('link', { name: `Build ${linked.id}` }).click()

  await expect(page).toHaveURL(`${section('builds')}#build-${linked.id}`)
  await expect(page.getByText('Step 1/7')).toBeVisible()
  await page.goBack()
  await expect(page.getByRole('tab', { name: 'Releases', selected: true })).toBeVisible()
})

test.describe('every source build screen fits desktop and phone', () => {
  const screens: Record<
    string,
    { url: string; ready: string; open?: (page: Page) => Promise<void> }
  > = {
    'Git create form': {
      url: '/web-services',
      ready: 'Linked source',
      open: async (page) => {
        await expect(page.getByTestId(`resource-row-${service.id}`)).toBeVisible()
        await page.getByRole('button', { name: 'New service' }).click()
        await page.getByRole('button', { name: 'Git repository' }).click()
        await page.getByLabel('Linked source').selectOption(repository.id)
      },
    },
    builds: { url: section('builds'), ready: 'BuildFailed' },
    'build logs': {
      url: section('builds'),
      ready: 'MSB1009',
      open: (page) =>
        page.getByRole('button', { name: `View logs for build ${failed.id}` }).click(),
    },
    'build logs from operations': {
      url: section('operations'),
      ready: 'MSB1009',
      open: (page) =>
        page.getByRole('button', { name: `View logs for build ${failed.id}` }).click(),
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
