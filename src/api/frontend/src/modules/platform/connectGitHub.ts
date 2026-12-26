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

export interface Obstacle {
  title: string
  text: string
  link?: string
}

const openApp = 'Open the app on GitHub'

const obstacles: Record<Exclude<GitHubInstallationStatus, 'Available'>, Obstacle> = {
  IncompleteAccess: {
    title: 'You cannot read every repository',
    text: 'A connection lets this tenant read all repositories that the app can read, so you need access to each of them. Ask someone who has it to connect the account, or remove the other repositories from the app on GitHub.',
    link: openApp,
  },
  Suspended: {
    title: 'Suspended on GitHub',
    text: 'The app is installed, but it is suspended and cannot read anything. Someone who manages the account can end this on GitHub.',
    link: openApp,
  },
  ContentsPermissionRequired: {
    title: 'The app may not read files',
    text: 'The app needs permission to read repository contents. Someone who manages the account can accept it on GitHub.',
    link: openApp,
  },
  CheckFailed: {
    title: 'Could not be checked',
    text: 'GitHub gave no clear answer about this account. This does not mean that you lack access. Checking again leads through GitHub.',
  },
}

const noRepositories: Obstacle = {
  title: 'No repositories yet',
  text: 'The app is installed, but it has no repositories to read. Choose repositories for it on GitHub, then connect the account again.',
  link: 'Choose repositories on GitHub',
}

/** Why an account cannot be connected now, and what the user can do about it. */
export const obstacleOf = ({ status, repositoryCount }: GitHubInstallation): Obstacle | null => {
  if (status === 'Available') return null
  return status === 'IncompleteAccess' && repositoryCount === 0 ? noRepositories : obstacles[status]
}

export interface ChoiceError {
  at: 'account' | 'name' | 'form'
  text: string
  /** The checked list is out of date, so the user has to go through GitHub again. */
  startAgain?: boolean
}

/** Messages about a refused choice, beside what the user can change. The setup stays open meanwhile. */
const choiceErrors: Record<string, ChoiceError> = {
  'git-providers.github.installation-already-linked': {
    at: 'account',
    text: 'This GitHub account is already connected to another tenant. It can belong to only one. Disconnect it there first, or choose another account.',
  },
  'git-providers.github.installation-changed': {
    at: 'account',
    text: 'This account changed on GitHub after vPole checked it. Start again to check your accounts.',
    startAgain: true,
  },
  'git-providers.github.installation-not-available': {
    at: 'account',
    text: 'This account cannot be connected with this setup. Start again to check your accounts.',
    startAgain: true,
  },
  'git-providers.connections.name-mismatch': {
    at: 'account',
    text: 'This account was connected to this tenant in the meantime, under another name. You find it on the page Integrations.',
  },
  'git-providers.connections.name-conflict': {
    at: 'name',
    text: 'Another connection of this tenant already has this name. Choose another name.',
  },
  'git-providers.provider.unavailable': {
    at: 'form',
    text: 'GitHub did not answer, so nothing was connected. Try again.',
  },
}

/** Without a known code the answer may have been lost after the account was connected. */
export const choiceError = (code: string): ChoiceError =>
  choiceErrors[code] ?? {
    at: 'form',
    text: 'vPole did not confirm that the account is connected. You can try again safely.',
  }

export const setupExpired = 'git-providers.github.setup-not-found'

const notConfigured =
  'The GitHub App of this vPole installation is not set up yet. A platform administrator can do this.'
const notInstalled =
  'GitHub did not report a new installation. If it asked an owner of the organization, connect the account after the owner agrees.'

const startErrors: Record<string, string> = {
  'git-providers.github.not-configured': notConfigured,
  'not-configured': notConfigured,
  'invalid-installation-callback': notInstalled,
  'unsupported-setup-action': notInstalled,
  'expired-or-invalid-state': 'This setup is older than ten minutes or was already used.',
  'invalid-oauth-callback': 'GitHub did not confirm the authorization. It may have been cancelled.',
  'oauth-verification-failed':
    'vPole could not read your accounts from GitHub. Try again in a moment.',
}

/** Why a setup ended before the list, from the return address or from a refused start. */
export const startError = (code: string) =>
  startErrors[code] ?? 'GitHub could not be opened. Try again.'
