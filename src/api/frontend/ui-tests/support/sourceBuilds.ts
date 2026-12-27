// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const created = '2026-11-01T09:00:00Z'

/** A GitHub App installation whose repositories the tenant may use. */
export const gitConnection = {
  id: 'connection-1',
  technicalName: 'example-github',
  provider: 'GitHub',
  accountLogin: 'example-organisation',
  accountType: 'Organization',
  repositorySelection: 'Selected',
  createdAtUtc: created,
  updatedAtUtc: created,
}

/** A repository of `gitConnection` linked to the tenant. */
export const sourceRepository = (changes: Record<string, unknown> = {}) => ({
  id: 'source-1',
  technicalName: 'payments-gateway-source',
  connectionId: gitConnection.id,
  externalRepositoryId: '9001',
  repositoryFullName: 'example-organisation/payments-gateway',
  repositoryUrl: 'https://github.com/example-organisation/payments-gateway',
  isPrivate: true,
  branch: 'main',
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  gitOps: null,
  ...changes,
})
type SourceRepository = ReturnType<typeof sourceRepository>

/** What vPole finds in a branch of `repository`: two ways to build it. */
export const repositoryAnalysis = (repository: SourceRepository, branch: string) => ({
  repositoryId: repository.externalRepositoryId,
  repositoryFullName: repository.repositoryFullName,
  branch,
  commitSha: 'a'.repeat(40),
  analyzedAtUtc: created,
  detectedFiles: ['src/Storefront.Web/Storefront.Web.csproj', 'worker/Dockerfile'],
  candidates: [
    {
      candidateKey: 'dotnet:src/Storefront.Web/Storefront.Web.csproj',
      kind: 'DotNet',
      displayName: 'Storefront.Web',
      sourceRoot: '.',
      manifestPath: 'src/Storefront.Web/Storefront.Web.csproj',
      confidence: 'High',
      signals: [],
      warnings: [],
      commands: [],
      startCommand: null,
      dockerfilePreview: 'FROM scratch AS web',
    },
    {
      candidateKey: 'dockerfile:worker/Dockerfile',
      kind: 'Dockerfile',
      displayName: 'worker',
      sourceRoot: 'worker',
      manifestPath: 'worker/Dockerfile',
      confidence: 'High',
      signals: [],
      warnings: ['The build context is the folder worker.'],
      commands: [],
      startCommand: null,
      dockerfilePreview: 'FROM scratch AS worker',
    },
  ],
})

/** `repository` as its connection offers it for linking. */
export const offeredRepository = (repository: SourceRepository) => ({
  id: repository.externalRepositoryId,
  name: 'payments-gateway',
  fullName: repository.repositoryFullName,
  htmlUrl: repository.repositoryUrl,
  isPrivate: true,
  defaultBranch: 'main',
  updatedAtUtc: created,
})

export const buildConfiguration = (
  service: { id: string; resourceGroupId: string },
  repository: SourceRepository,
  changes: { recipe: { dockerfile: string } },
) => ({
  id: 'build-config-1',
  technicalName: 'payments-gateway-build',
  revision: 1,
  sourceRepositoryId: repository.id,
  webServiceId: service.id,
  resourceGroupId: service.resourceGroupId,
  createdByUserId: 'user-ada',
  createdAtUtc: created,
  updatedAtUtc: created,
  gitOps: null,
  ...changes,
})
type BuildConfiguration = ReturnType<typeof buildConfiguration>

/** A successful build of `configuration`; `state` varies its progress and outcome. */
export const buildJob = (
  id: string,
  configuration: BuildConfiguration,
  repository: SourceRepository,
  state: Record<string, unknown> = {},
) => ({
  id,
  configurationId: configuration.id,
  sourceRepositoryId: repository.id,
  webServiceId: configuration.webServiceId,
  resourceGroupId: configuration.resourceGroupId,
  branch: repository.branch,
  commitSha: 'c'.repeat(40),
  recipe: configuration.recipe,
  state: {
    status: 'succeeded',
    phase: null,
    startedAtUtc: created,
    completedAtUtc: created,
    imageReference: `registry.example.com/tenant-a/payments-gateway@sha256:${'d'.repeat(64)}`,
    imageDigest: `sha256:${'d'.repeat(64)}`,
    releaseId: 'release-1',
    failureCode: null,
    failureMessage: null,
    ...state,
  },
  createdAtUtc: created,
  updatedAtUtc: created,
})

/** The complete output of a finished build: `lines` with the first on stdout and the rest on stderr. */
export const buildLog = (job: { id: string; webServiceId: string }, lines: string[]) => ({
  buildJobId: job.id,
  webServiceId: job.webServiceId,
  captureState: 'Completed',
  entries: lines.map((text, index) => ({
    sequence: index + 1,
    stream: index ? 'stderr' : 'stdout',
    text,
    recordedAtUtc: created,
  })),
  // The cursor is the sequence of the last returned entry.
  nextSequence: lines.length,
  lastSequence: lines.length,
  hasMore: false,
  truncated: false,
  expiresAtUtc: null,
  capturedBytes: 512,
  maximumBytes: 1048576,
})
