// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { RepositoryAnalysis } from './gitTypes'

export type GitHubConnectionNotice =
  | { status: 'confirming' }
  | { status: 'connected'; connectionId: string }
  | { status: 'error'; reason: string }

/** The failure that a GitHub setup reports when it returns to the console. */
export function readGitHubNotice(search: string): GitHubConnectionNotice | null {
  const query = new URLSearchParams(search)
  return query.get('github') === 'error'
    ? { status: 'error', reason: query.get('reason') ?? 'unknown-error' }
    : null
}

export interface IntegrationSelectionState {
  connectionId: string | null
  repositoryId: string | null
  branch: string
  analysis: RepositoryAnalysis | null
  candidateKey: string | null
}

export const initialIntegrationSelection: IntegrationSelectionState = {
  connectionId: null,
  repositoryId: null,
  branch: '',
  analysis: null,
  candidateKey: null,
}

export type IntegrationSelectionAction =
  | { type: 'connectionsLoaded'; connectionIds: string[] }
  | { type: 'selectConnection'; connectionId: string | null }
  | { type: 'selectRepository'; repositoryId: string | null; defaultBranch: string }
  | { type: 'selectBranch'; branch: string }
  | { type: 'analysisLoaded'; analysis: RepositoryAnalysis }
  | { type: 'selectCandidate'; candidateKey: string }

export function integrationSelectionReducer(
  state: IntegrationSelectionState,
  action: IntegrationSelectionAction,
): IntegrationSelectionState {
  switch (action.type) {
    case 'connectionsLoaded': {
      const connectionId =
        state.connectionId && action.connectionIds.includes(state.connectionId)
          ? state.connectionId
          : (action.connectionIds[0] ?? null)
      return connectionId === state.connectionId
        ? state
        : { ...initialIntegrationSelection, connectionId }
    }
    case 'selectConnection':
      return { ...initialIntegrationSelection, connectionId: action.connectionId }
    case 'selectRepository':
      return {
        ...state,
        repositoryId: action.repositoryId,
        branch: action.defaultBranch,
        analysis: null,
        candidateKey: null,
      }
    case 'selectBranch':
      return {
        ...state,
        branch: action.branch,
        analysis: null,
        candidateKey: null,
      }
    case 'analysisLoaded':
      return {
        ...state,
        analysis: action.analysis,
        candidateKey:
          action.analysis.candidates.length === 1
            ? action.analysis.candidates[0].candidateKey
            : null,
      }
    case 'selectCandidate':
      return { ...state, candidateKey: action.candidateKey }
  }
}
