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
  useTheme,
} from './support/layout'
import { resourceGroup, serviceWorkspace, webService } from './support/resources'
import { ada, alpha, memberOf, page as pageOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

const created = '2026-11-01T09:00:00Z'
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
const repository = {
  id: 'source-1',
  technicalName: 'payments-gateway-source',
  connectionId: 'connection-1',
  externalRepositoryId: '9001',
  repositoryFullName: 'example-organisation/' + 'payments-'.repeat(4) + 'gateway',
  repositoryUrl: 'https://github.com/example-organisation/payments-gateway',
  isPrivate: true,
  branch: 'release/' + '2026-11-'.repeat(3) + 'hotfix',
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  gitOps: null,
}
const configuration = {
  id: 'build-config-1',
  technicalName: 'payments-gateway-build',
  revision: 1,
  sourceRepositoryId: repository.id,
  webServiceId: service.id,
  resourceGroupId: group.id,
  recipe: { dockerfile },
  createdByUserId: 'user-ada',
  createdAtUtc: created,
  updatedAtUtc: created,
  gitOps: null,
}
const job = (id: string, state: Record<string, unknown>) => ({
  id,
  configurationId: configuration.id,
  sourceRepositoryId: repository.id,
  webServiceId: service.id,
  resourceGroupId: group.id,
  branch: repository.branch,
  commitSha: 'c'.repeat(40),
  recipe: { dockerfile },
  state: {
    status: 'Succeeded',
    phase: null,
    startedAtUtc: created,
    completedAtUtc: created,
    imageReference: `registry.example.com/${'tenant-a/'.repeat(3)}payments-gateway@sha256:${'d'.repeat(64)}`,
    imageDigest: `sha256:${'d'.repeat(64)}`,
    releaseId: 'release-1',
    failureCode: null,
    failureMessage: null,
    ...state,
  },
  createdAtUtc: created,
  updatedAtUtc: created,
})
const failed = job('build-failed', {
  status: 'Failed',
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
  api.json('GET', '/api/v1/git-provider-connections', [
    {
      id: repository.connectionId,
      technicalName: 'example-github',
      provider: 'GitHub',
      accountLogin: 'example-organisation',
      accountType: 'Organization',
      repositorySelection: 'Selected',
      createdAtUtc: created,
      updatedAtUtc: created,
    },
  ])
  api.json('GET', `/api/v1/git-provider-connections/${repository.connectionId}/repositories`, {
    items: [
      {
        id: repository.externalRepositoryId,
        name: 'payments-gateway',
        fullName: repository.repositoryFullName,
        htmlUrl: repository.repositoryUrl,
        isPrivate: true,
        defaultBranch: 'main',
        updatedAtUtc: created,
      },
    ],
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
  api.json('GET', `/api/v1/source-build-jobs/${failed.id}/logs`, {
    buildJobId: failed.id,
    webServiceId: service.id,
    captureState: 'Completed',
    entries: [
      'Step 4/7 : RUN dotnet publish src/Payments.Gateway/Payments.Gateway.csproj -c Release',
      `MSBUILD : error MSB1009: Project file does not exist. Switch: ${'src/'.repeat(12)}Payments.Gateway.csproj`,
    ].map((text, index) => ({
      sequence: index + 1,
      stream: index ? 'stderr' : 'stdout',
      text,
      recordedAtUtc: created,
    })),
    // The cursor is the sequence of the last returned entry.
    nextSequence: 2,
    lastSequence: 2,
    hasMore: false,
    truncated: false,
    expiresAtUtc: null,
    capturedBytes: 512,
    maximumBytes: 1048576,
  })
}

const section = (name: string) =>
  `/?view=web-services&resource=${service.id}&tenant=${alpha.id}&section=${name}`

test.describe('every source build screen fits desktop and phone', () => {
  const screens: Record<
    string,
    { url: string; ready: string; open?: (page: Page) => Promise<void> }
  > = {
    'Git create form': {
      url: '/?view=web-services',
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
      url: '/?view=web-services',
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
          if (screen.url.includes('section=')) await expectSelectedSectionVisible(page)
        }
      })
})
