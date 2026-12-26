// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitHubInstallation } from '../src/modules/platform/gitTypes'
import type { FakePoleApi, RecordedRequest } from '../ui-tests/support/fakePoleApi'

const account = (
  installationId: string,
  accountLogin: string,
  changes: Partial<GitHubInstallation> = {},
): GitHubInstallation => ({
  installationId,
  accountLogin,
  accountType: 'Organization',
  repositorySelection: 'Selected',
  repositoryCount: 4,
  status: 'Available',
  connectedAs: null,
  gitHubUrl: `https://github.com/organizations/${accountLogin}/settings/installations/${installationId}`,
  ...changes,
})

const installed = account('43', 'Ada-Lovelace', {
  accountType: 'User',
  repositorySelection: 'All',
  repositoryCount: 17,
  gitHubUrl: 'https://github.com/settings/installations/43',
})

/** What a setup shows, by its token: `/integrations/connect?github=choose#github-setup=<token>`. */
const setups: Record<string, GitHubInstallation[]> = {
  accounts: [
    account('42', 'example-org'),
    installed,
    account('44', 'acme', { connectedAs: 'acme-github' }),
    account('45', 'shared-org', { repositoryCount: 1 }),
    account('46', 'large-org', { status: 'IncompleteAccess', repositoryCount: null }),
    account('50', 'empty-org', { status: 'IncompleteAccess', repositoryCount: 0 }),
    account('47', 'paused-org', { status: 'Suspended', repositoryCount: null }),
    account('48', 'old-org', { status: 'ContentsPermissionRequired', repositoryCount: null }),
    account('49', 'silent-org', { status: 'CheckFailed', repositoryCount: null }),
  ],
  one: [installed],
  blocked: [
    account('46', 'large-org', { status: 'IncompleteAccess', repositoryCount: null }),
    account('49', 'silent-org', { status: 'CheckFailed', repositoryCount: null }),
  ],
  none: [],
}

/** The return from GitHub to the console. The time makes the browser load the page like after GitHub. */
export const gitHubReturn = (example: string, installationId?: string) =>
  `/integrations/connect?github=choose&returned=${Date.now()}#github-setup=${example}` +
  (installationId ? `&installation=${installationId}` : '')

const problem = (status: number, code: string, title: string) => ({
  status,
  headers: { 'Content-Type': 'application/problem+json' },
  body: { status, code, title },
})

/** The answers about a GitHub setup. `shared-org` belongs to another tenant; the name `taken` is in use. */
export const answerGitHubSetup = (api: FakePoleApi) => {
  const root = '/api/v1/git-provider-connections/github'
  const sent = (request: RecordedRequest) => (request.body ?? {}) as Record<string, string>
  const expired = problem(
    404,
    'git-providers.github.setup-not-found',
    'The GitHub setup expired, was already used, or was started by another user or tenant',
  )
  api.on('POST', `${root}/installations`, (request) => {
    const items = setups[sent(request).setupToken]
    return items ? { status: 200, body: { items, hasMore: false } } : expired
  })
  api.on('POST', `${root}/connect`, (request) => {
    const { setupToken, installationId, technicalName } = sent(request)
    if (!setups[setupToken]) return expired
    if (installationId === '45')
      return problem(
        409,
        'git-providers.github.installation-already-linked',
        'This GitHub installation belongs to another tenant',
      )
    if (technicalName === 'taken')
      return problem(
        409,
        'git-providers.connections.name-conflict',
        'The connection technical name is already used',
      )
    return { status: 200, body: { connectionId: 'connection-git' } }
  })
}
