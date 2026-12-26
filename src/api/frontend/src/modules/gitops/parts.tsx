// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { StatusBadge } from '../../ui/components'
import { kindLabel } from './resourceKinds'
import { shortCommit, type StateWords } from './texts'
import type { GitOpsSource, ResourceIdentity } from './types'

export const State = ({ words, testId }: { words: StateWords; testId?: string }) => (
  <StatusBadge tone={words.tone} data-testid={testId}>
    {words.label}
  </StatusBadge>
)

/** A short commit that opens on GitHub; the tooltip has all of it. */
export function CommitLink({
  commit,
  repository,
  linked = true,
}: {
  commit: string
  repository: GitOpsSource['repository']
  /** False when the commit may belong to a repository that the source read before. */
  linked?: boolean
}) {
  const text = <code title={commit}>{shortCommit(commit)}</code>
  return linked && repository.provider === 'GitHub' && /^https:\/\//.test(repository.displayUrl) ? (
    <a href={`${repository.displayUrl}/commit/${commit}`} target="_blank" rel="noreferrer">
      {text}
    </a>
  ) : (
    text
  )
}

/** The name of a resource, which opens its page when the console has one, and its kind. */
export function ResourceName({
  resource,
  resourceTypeId,
}: {
  resource: ResourceIdentity
  resourceTypeId?: string | null
}) {
  const { navigation, resourceTypes } = useAppServices()
  return (
    <>
      {resourceTypeId && resourceTypes.some(({ id }) => id === resourceTypeId) ? (
        <a href={navigation.resourceHref({ resourceTypeId, resourceId: resource.resourceId })}>
          {resource.name}
        </a>
      ) : (
        <strong>{resource.name}</strong>
      )}
      <p className="field__hint">{kindLabel(resource.kind, resourceTypes)}</p>
    </>
  )
}
