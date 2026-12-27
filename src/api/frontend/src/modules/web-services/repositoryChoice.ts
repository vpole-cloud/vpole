// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchSourceRepositories, linkProviderRepository } from '../../api'
import type { useApiScope } from '../../data/useApiScope'
import type { AppServices } from '../../shell/contracts'
import type { SourceRepository } from '../../types'

/** A branch of a repository on GitHub, whether the tenant is connected to it or not. */
export interface RepositoryChoice {
  connectionId: string
  repositoryId: string
  fullName: string
  branch: string
  /** The name that the repository gets in vPole when it is connected now. */
  technicalName: string
}

export const connectedRepository = (
  sources: readonly SourceRepository[],
  { connectionId, repositoryId, branch }: Omit<RepositoryChoice, 'fullName' | 'technicalName'>,
) =>
  sources.find(
    (source) =>
      source.connectionId === connectionId &&
      source.externalRepositoryId === repositoryId &&
      source.branch === branch,
  )

/**
 * Connects the repository to the tenant, unless it is connected already. It always asks the server first:
 * the answer to an earlier attempt can be lost, and a second press must not connect it again.
 */
export async function connectRepository(
  api: Pick<AppServices['api'], 'baseUrl' | 'tenantId'>,
  scope: ReturnType<typeof useApiScope>,
  choice: RepositoryChoice,
  signal?: AbortSignal,
): Promise<string> {
  const guard = () => {
    if (signal?.aborted || !scope.isCurrent()) throw new DOMException('Aborted', 'AbortError')
  }
  const sources = await fetchSourceRepositories(
    api.baseUrl,
    scope.credential(),
    api.tenantId,
    signal,
  )
  guard()
  const connected = connectedRepository(sources, choice)
  if (connected) return connected.id
  // Without the signal: a write that the server may already have is not cancelled halfway.
  const { id } = await linkProviderRepository(
    api.baseUrl,
    choice.connectionId,
    choice.repositoryId,
    choice.branch,
    choice.technicalName,
    scope.credential(),
    api.tenantId,
  )
  guard()
  void scope.session.client.invalidateQueries({ queryKey: scope.key(['git', 'sources']) })
  return id
}
