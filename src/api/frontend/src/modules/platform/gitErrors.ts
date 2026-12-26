// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { directoryName, repositoryName } from '../gitops/texts'
import type { GitOpsSource } from '../gitops/types'

type ConnectionSource = Pick<
  GitOpsSource['repository'],
  'displayUrl' | 'externalRepositoryId' | 'branch' | 'manifestDirectory'
>

const usedByGitOps = 'git-providers.connections.has-gitops-sources'

/** The message of a refused action. The server names the sources only to a user who may read them. */
export function gitActionError(error: unknown): string {
  if (!(error instanceof Error)) return ''
  if (!(error instanceof ApiError) || error.code !== usedByGitOps) return error.message
  const { sources, sourceCount } = (error.problem ?? {}) as {
    sources?: ConnectionSource[]
    sourceCount?: number
  }
  if (!sources?.length)
    return 'GitOps still reads through this connection. On the GitOps page, move its sources to another repository or detach them from Git. Then disconnect.'
  const names = sources
    .map((source) => `${repositoryName(source)} (${source.branch}, ${directoryName(source)})`)
    .join(', ')
  const more = (sourceCount ?? 0) - sources.length
  return `GitOps still reads through this connection: ${names}${more > 0 ? ` and ${more} more` : ''}. On the GitOps page, move each source to another repository or detach it from Git. Then disconnect.`
}
