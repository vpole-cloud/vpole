// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { gitProviderPermissions } from '../platform/permissions'
import { freeTechnicalName } from './newService'
import { connectedRepository, type RepositoryChoice } from './repositoryChoice'
import { useGitSourceSelection } from './useGitSourceSelection'

/** The choice of a repository, its branch and how vPole builds it. `CodeFields` shows it. */
export function useCode({
  canUse,
  active,
}: {
  /** Whether the reader may build from a repository here. */
  canUse: boolean
  active: boolean
}) {
  const { api, tenant } = useAppServices()
  // Every reader of the repositories may analyze one, but only some may connect it to the tenant.
  const canConnect = canUse && tenant.can(gitProviderPermissions.manage)
  const manager = useGitSourceSelection(api, canUse, active && canUse)
  const { connectionId, repositoryId, branch, analysis, candidateKey } = manager.selection
  /** The Dockerfiles that the reader changed, each for its branch and way to build. */
  const [edits, setEdits] = useState<Record<string, string>>({})
  const [ownName, setOwnName] = useState<string | null>(null)

  const offered = manager.sources.filter((source) => source.connectionId === connectionId)
  const repositories = [
    ...new Map([
      ...offered.map((source) => [source.externalRepositoryId, source.repositoryFullName] as const),
      ...(canConnect ? manager.repositories.map((item) => [item.id, item.fullName] as const) : []),
    ]),
  ].map(([id, fullName]) => ({ id, fullName }))
  const connectedBranches = offered
    .filter((source) => source.externalRepositoryId === repositoryId)
    .map((source) => source.branch)
  const branches = [
    ...new Set([
      ...(canConnect && branch ? [branch] : []),
      ...connectedBranches,
      ...(canConnect ? manager.branches.map((item) => item.name) : []),
    ]),
  ]
  const fullName = repositories.find((item) => item.id === repositoryId)?.fullName
  const connected =
    connectionId && repositoryId
      ? connectedRepository(manager.sources, { connectionId, repositoryId, branch })
      : undefined
  const taken = manager.sources.map((source) => source.technicalName)
  const technicalName =
    ownName ?? freeTechnicalName(fullName?.split('/').at(-1) ?? '', branch, taken)
  const available = Boolean(fullName && branches.includes(branch))
  const repository: RepositoryChoice | null =
    connectionId && repositoryId && fullName && available
      ? { connectionId, repositoryId, fullName, branch, technicalName }
      : null

  const plan = analysis?.candidates.find((item) => item.candidateKey === candidateKey)
  const dockerfileKey = [connectionId, repositoryId, branch, candidateKey].join('\n')
  // While vPole offers ways to build and none is chosen, the page shows no Dockerfile, so there is none.
  const undecided = Boolean(analysis?.candidates.length) && !plan
  const dockerfile = undecided ? '' : (edits[dockerfileKey] ?? plan?.dockerfilePreview ?? '')

  // The page looks at a branch as soon as it is chosen, and once: after a failure the reader decides.
  const wanted = canUse && active && available && !analysis ? `${repositoryId}\n${branch}` : ''
  const looked = useRef('')
  const { analyze, busy } = manager
  useEffect(() => {
    if (wanted === looked.current) return
    // A branch that was left and chosen again needs a new look: the answer for the first one is dropped.
    looked.current = ''
    if (!wanted || busy) return
    looked.current = wanted
    void analyze()
  }, [wanted, busy, analyze])

  return {
    manager,
    canConnect,
    repositories,
    branches,
    repository,
    /** The repository as the tenant has it, when it is connected already. */
    connected,
    technicalName,
    setTechnicalName: setOwnName,
    plan,
    dockerfile,
    setDockerfile: (text: string) => setEdits((current) => ({ ...current, [dockerfileKey]: text })),
    selectRepository: (id: string) => {
      setOwnName(null)
      manager.selectRepository(
        id,
        (canConnect && manager.repositories.find((item) => item.id === id)?.defaultBranch) ||
          offered.find((source) => source.externalRepositoryId === id)?.branch ||
          '',
      )
    },
    selectBranch: (name: string) => {
      setOwnName(null)
      manager.selectBranch(name)
    },
    dirty: Boolean(repositoryId || Object.keys(edits).length > 0 || ownName),
  }
}
export type Code = ReturnType<typeof useCode>
