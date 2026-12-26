// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitHubInstallation, GitHubInstallationStatus } from './gitTypes'

/** The connection name offered for an account: its login as a technical name. */
export const offeredName = (login: string) =>
  login
    .toLowerCase()
    .replace(/[^a-z0-9-]+/g, '-')
    .replace(/^[^a-z]+/, '')
    .slice(0, 63)
    .replace(/-+$/, '')

export const accountKind = ({ accountType }: GitHubInstallation) =>
  accountType === 'Organization' ? 'GitHub organization' : 'Personal account'

export const readableRepositories = ({
  repositorySelection,
  repositoryCount,
}: GitHubInstallation) => {
  if (repositoryCount === null) return ''
  const count = repositoryCount === 1 ? '1 repository' : `${repositoryCount} repositories`
  return repositorySelection === 'All'
    ? `all repositories, now ${repositoryCount}`
    : `${count} selected on GitHub`
}

/** Why an account cannot be connected now, and what the user can do about it. */
export const obstacles: Record<
  Exclude<GitHubInstallationStatus, 'Available'>,
  { title: string; text: string; link?: string }
> = {
  IncompleteAccess: {
    title: 'You cannot read every repository',
    text: 'A connection lets this tenant read all repositories that the app can read, so you need access to each of them. Ask someone who has it to connect the account, or remove the other repositories from the app on GitHub.',
    link: 'Open the app on GitHub',
  },
  Suspended: {
    title: 'Suspended on GitHub',
    text: 'The app is installed, but it is suspended and cannot read anything. Someone who manages the account can end this on GitHub.',
    link: 'Open the app on GitHub',
  },
  ContentsPermissionRequired: {
    title: 'The app may not read files',
    text: 'The app needs permission to read repository contents. Someone who manages the account can accept it on GitHub.',
    link: 'Open the app on GitHub',
  },
  CheckFailed: {
    title: 'Could not be checked',
    text: 'GitHub gave no clear answer about this account. This does not mean that you lack access. Check again in a moment.',
  },
}

/** Messages about a refused choice. The setup stays open, so another account or name can follow. */
export const choiceErrors: Record<string, string> = {
  'git-providers.github.installation-already-linked':
    'This GitHub account is already connected to another tenant. It can belong to only one. Disconnect it there first, or choose another account.',
  'git-providers.connections.name-conflict':
    'Another connection of this tenant already has this name. Choose another name.',
  'git-providers.github.installation-changed':
    'This account changed on GitHub after vPole checked it. Check your accounts again.',
}

export const setupExpired = 'git-providers.github.setup-not-found'
