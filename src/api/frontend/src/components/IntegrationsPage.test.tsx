// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { GitIntegrationsManager } from '../modules/platform/useGitIntegrationsManager'
import { gitProviderPermissions } from '../modules/platform/permissions'
import { AppContext } from '../shell/AppContext'
import type { AppServices } from '../shell/contracts'
import { canFor } from '../test/permissionCatalog'
import { createTestApp } from '../test/TestApp'
import type { TenantRole } from '../types'
import { IntegrationsPage } from './IntegrationsPage'

let app: ReturnType<typeof createTestApp>
const manager = {
  status: 'success',
  error: '',
  actionStatus: 'idle',
  actionError: '',
  analysisStale: false,
  connectionsRead: { resource: [], isCurrent: true, status: 'success', failure: '' },
  connections: [
    {
      id: 'connection',
      technicalName: 'github',
      provider: 'GitHub',
      accountLogin: 'acme',
      accountType: 'Organization',
      repositorySelection: 'Selected',
      createdAtUtc: '2026-12-01T00:00:00Z',
      updatedAtUtc: '2026-12-01T00:00:00Z',
    },
  ],
  repositories: [
    {
      id: 'repository',
      name: 'app',
      fullName: 'acme/app',
      htmlUrl: 'https://github.test/acme/app',
      isPrivate: true,
      defaultBranch: 'main',
    },
  ],
  repositoryStatus: 'success',
  repositoryPage: 1,
  hasMoreRepositories: false,
  branches: [{ name: 'main', commitSha: 'abc', isProtected: false }],
  branchStatus: 'success',
  branchPage: 1,
  hasMoreBranches: false,
  selection: {
    connectionId: 'connection',
    repositoryId: 'repository',
    branch: 'main',
    analysis: null,
    candidateKey: null,
  },
  sourceRepositories: [
    {
      id: 'source',
      technicalName: 'app-source',
      connectionId: 'connection',
      externalRepositoryId: 'other',
      repositoryFullName: 'acme/other',
      repositoryUrl: 'https://github.test/acme/other',
      isPrivate: true,
      branch: 'main',
      revision: 1,
      createdAtUtc: '2026-12-01T00:00:00Z',
      updatedAtUtc: '2026-12-01T00:00:00Z',
    },
  ],
  busySourceRepositoryId: null,
  technicalName: '',
  connectionNameValid: false,
  sourceTechnicalName: 'app-source',
  sourceNameValid: true,
  analyze: vi.fn(),
  reanalyze: vi.fn(),
  link: vi.fn(),
  unlink: vi.fn(),
  disconnect: vi.fn(),
  connectGitHub: vi.fn(),
  refresh: vi.fn(),
  selectConnection: vi.fn(),
  selectRepository: vi.fn(),
  selectBranch: vi.fn(),
  selectRepositoryPage: vi.fn(),
  selectBranchPage: vi.fn(),
  selectCandidate: vi.fn(),
  setTechnicalName: vi.fn(),
  setSourceTechnicalName: vi.fn(),
} as unknown as GitIntegrationsManager

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  vi.clearAllMocks()
  app = createTestApp()
})
afterEach(async () => {
  await act(async () => app.root.unmount())
  app.container.remove()
})

async function render(role: TenantRole) {
  const can = canFor(role)
  await act(async () =>
    app.root.render(
      <AppContext.Provider value={{ tenant: { can } } as unknown as AppServices}>
        <IntegrationsPage
          manager={manager}
          notice={null}
          onDismissNotice={() => {}}
          canManageProviders={can(gitProviderPermissions.manage)}
          canAnalyze={can(gitProviderPermissions.read)}
        />
      </AppContext.Provider>,
    ),
  )
}
const button = (label: string) =>
  [...app.container.querySelectorAll('button')].find((item) => item.textContent === label)!

it('lets a Member analyze and reanalyze repositories but not link or unlink them', async () => {
  await render('Member')
  expect(button('Analyze').disabled).toBe(false)
  expect(button('Reanalyze').disabled).toBe(false)
  expect(button('Link repository').disabled).toBe(true)
  expect(button('Unlink').disabled).toBe(true)
  await act(async () => button('Analyze').click())
  await act(async () => button('Reanalyze').click())
  expect(manager.analyze).toHaveBeenCalledTimes(1)
  expect(manager.reanalyze).toHaveBeenCalledWith('source')
})

it('lets an Admin link and unlink repositories', async () => {
  await render('Admin')
  expect(button('Analyze').disabled).toBe(false)
  expect(button('Link repository').disabled).toBe(false)
  expect(button('Unlink').disabled).toBe(false)
})
