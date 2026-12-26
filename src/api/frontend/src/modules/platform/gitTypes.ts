// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'

export type GitProviderKind = 'GitHub'
export type GitProviderAccountType = 'User' | 'Organization'
export type GitProviderRepositorySelection = 'All' | 'Selected'
export type SourceBuildPlanKind = 'Dockerfile' | 'DotNet' | 'Node'
export type SourceBuildPlanConfidence = 'High' | 'Medium' | 'Low'

export interface GitProviderConnection {
  id: string
  technicalName: string
  provider: GitProviderKind
  accountLogin: string
  accountType: GitProviderAccountType
  repositorySelection: GitProviderRepositorySelection
  createdAtUtc: string
  updatedAtUtc: string
}

export interface BeginGitHubInstallationResponse {
  installUrl: string
  expiresAtUtc: string
}

export interface ConnectGitHubInstallationResponse {
  connectionId: string
}

export interface ProviderRepository {
  id: string
  name: string
  fullName: string
  htmlUrl: string
  isPrivate: boolean
  defaultBranch: string
  updatedAtUtc?: string | null
}

export interface ProviderBranch {
  name: string
  commitSha: string
  isProtected: boolean
}

export interface GitProviderPage<T> {
  items: T[]
  page: number
  pageSize: number
  hasMore: boolean
}

export interface SourceBuildPlan {
  candidateKey: string
  kind: SourceBuildPlanKind
  displayName: string
  sourceRoot: string
  manifestPath: string
  confidence: SourceBuildPlanConfidence
  signals: string[]
  warnings: string[]
  commands: string[]
  startCommand?: string | null
  dockerfilePreview: string
}

export interface RepositoryAnalysis {
  repositoryId: string
  repositoryFullName: string
  branch: string
  commitSha: string
  analyzedAtUtc: string
  detectedFiles: string[]
  candidates: SourceBuildPlan[]
}

export interface SourceRepository {
  id: string
  gitOps?: GitOpsStatus | null
  technicalName: string
  connectionId: string
  externalRepositoryId: string
  repositoryFullName: string
  repositoryUrl: string
  isPrivate: boolean
  branch: string
  revision: number
  createdAtUtc: string
  updatedAtUtc: string
}

export interface AuthorizeGitHubResponse {
  authorizeUrl: string
  expiresAtUtc: string
}

export type GitHubInstallationStatus =
  'Available' | 'IncompleteAccess' | 'Suspended' | 'ContentsPermissionRequired' | 'CheckFailed'

/** An installation of the GitHub App that the GitHub user of a setup can see. */
export interface GitHubInstallation {
  installationId: string
  accountLogin: string
  accountType: 'User' | 'Organization'
  repositorySelection: 'All' | 'Selected'
  /** Null when the user cannot read every repository, or when vPole did not count them. */
  repositoryCount: number | null
  status: GitHubInstallationStatus
  /** The name of the connection when this tenant already uses the installation. */
  connectedAs: string | null
  /** The page of the installation on GitHub, when GitHub gave a usable address. */
  gitHubUrl: string | null
}

export interface GitHubInstallations {
  items: GitHubInstallation[]
  hasMore: boolean
}
