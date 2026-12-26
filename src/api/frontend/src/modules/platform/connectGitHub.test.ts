// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import {
  choiceError,
  obstacleOf,
  offeredName,
  readableRepositories,
  startError,
} from './connectGitHub'
import type { GitHubInstallation } from './gitTypes'

const installation: GitHubInstallation = {
  installationId: '42',
  accountLogin: 'Acme',
  accountType: 'Organization',
  repositorySelection: 'Selected',
  repositoryCount: 1,
  status: 'Available',
  connectedAs: null,
  gitHubUrl: null,
}

describe('connecting a GitHub account', () => {
  it.each([
    ['Ada-Lovelace', 'ada-lovelace'],
    ['7-Up_team', 'up-team'],
    ['name-', 'name'],
    [`a${'-b'.repeat(40)}`, `a${'-b'.repeat(31)}`],
    ['42', ''],
  ])('offers for %s a name that the server accepts, or none', (login, name) => {
    expect(offeredName(login)).toBe(name)
  })

  it('says how much the tenant will read', () => {
    expect(readableRepositories(installation)).toBe('1 repository selected on GitHub')
    expect(
      readableRepositories({ ...installation, repositorySelection: 'All', repositoryCount: 17 }),
    ).toBe('all repositories, now 17')
  })

  it('tells an account without repositories from one that the user can only partly read', () => {
    const partly = { ...installation, status: 'IncompleteAccess' as const }
    expect(obstacleOf({ ...partly, repositoryCount: 0 })?.title).toBe('No repositories yet')
    expect(obstacleOf({ ...partly, repositoryCount: null })?.title).toBe(
      'You cannot read every repository',
    )
    expect(obstacleOf(installation)).toBeNull()
  })

  it('has a message for codes that it does not know', () => {
    expect(choiceError('new-code').at).toBe('form')
    expect(startError('new-code')).toBe('GitHub could not be opened. Try again.')
  })
})
