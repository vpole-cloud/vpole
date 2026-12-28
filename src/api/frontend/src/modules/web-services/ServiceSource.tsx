// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { accessDenied } from '../../shell/permissions'
import { gitProviderPermissions } from '../platform/permissions'
import { sourceBuildPermissions } from './permissions'
import type { WebService } from './types'
import { useSourceReads } from './useSourceBuilds'

/** The repository and the branch that vPole builds the service from. Empty for a service that runs an image. */
export function ServiceSource({ service }: { service: WebService }) {
  const { api, tenant } = useAppServices()
  const { resourceGroupId } = service
  const configurationId = service.spec.imageAuthority?.configurationId
  // The configuration names the repository only by its ID, so one read without the other says nothing.
  const readable =
    tenant.can(sourceBuildPermissions.read, { resourceGroupId }) &&
    !accessDenied(tenant, gitProviderPermissions.read)
  const enabled = Boolean(configurationId) && readable
  const { configurations, sources } = useSourceReads(api, {
    enabled,
    readSources: enabled,
    active: true,
  })
  if (!configurationId) return null
  const configuration = configurations.resource?.find((item) => item.id === configurationId)
  const repository = sources.resource?.find((item) => item.id === configuration?.sourceRepositoryId)
  const failed = configurations.failure || sources.failure
  const loading = enabled && !failed && !(configurations.resource && sources.resource)
  return (
    <div className="copy-fact--wide">
      <dt>Source</dt>
      <dd>
        {repository ? (
          <>
            <a href={repository.repositoryUrl} target="_blank" rel="noopener noreferrer">
              {repository.repositoryFullName}
            </a>
            , branch {repository.branch}
          </>
        ) : loading ? (
          'Loading…'
        ) : failed ? (
          'Git. The repository could not be read.'
        ) : (
          'Git'
        )}
      </dd>
    </div>
  )
}
