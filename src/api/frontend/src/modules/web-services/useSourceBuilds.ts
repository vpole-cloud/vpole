// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchSourceRepositories } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import type { LoadStatus } from '../../types'
import {
  createSourceBuildConfiguration,
  deleteSourceBuildConfiguration,
  fetchSourceBuildConfigurations,
  fetchSourceBuildJobs,
  startSourceBuild,
  updateSourceBuildRecipe,
} from './buildApi'
import type { SourceBuildConfiguration, SourceBuildJob, SourceBuildRecipe } from './buildTypes'
import { connectRepository, type RepositoryChoice } from './repositoryChoice'
import { invalidateWebServiceState } from './invalidate'
import { gitInterests } from '../platform/gitRealtime'

interface Options {
  apiBaseUrl: string
  token?: string
  tenantId?: string
  webServiceId?: string | null
  enabled: boolean
  /** `pole/source-builds.write`: configure and start builds. */
  canWrite: boolean
  /** Whether to read the linked repositories, which belong to the tenant's Git providers. */
  readSources?: boolean
}
const terminal = new Set(['succeeded', 'failed'])

/**
 * The newest builds of a service. Every part of the page shares one read. `running` has not ended yet.
 * `building` has no stored image, so another build would make it fail. After that a newer build only
 * replaces its deployment, and that is the way out of a deployment that keeps failing.
 */
export function useSourceBuildJobs(
  api: { baseUrl: string; token?: string; tenantId?: string },
  webServiceId: string | null | undefined,
  { enabled, active }: { enabled: boolean; active: boolean },
) {
  const { credential } = useApiScope(api)
  const realtime = [
    {
      topic: 'source-builds' as const,
      tenantId: api.tenantId,
      resourceId: webServiceId ?? undefined,
    },
  ]
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['source-builds', 'jobs', webServiceId],
    enabled: enabled && Boolean(webServiceId),
    active,
    realtime,
    interval: 20000,
    load: (signal) =>
      fetchSourceBuildJobs(api.baseUrl, webServiceId!, credential(), api.tenantId, signal),
  })
  const running = read.resource?.items.find((job) => !terminal.has(job.state.status))
  useVisibleRefresh(active && Boolean(running), read.refresh, 2500, realtime)
  const building = read.resource?.items.find(
    ({ state: { status } }) => !terminal.has(status) && status !== 'deploying',
  )
  return { ...read, running, building }
}

/** The build configurations and the linked repositories of the tenant. Every part of a page shares the reads. */
export function useSourceReads(
  api: { baseUrl: string; token?: string; tenantId?: string },
  { enabled, readSources, active }: { enabled: boolean; readSources: boolean; active: boolean },
) {
  const { credential } = useApiScope(api)
  const { baseUrl, tenantId } = api
  const scope = [baseUrl, tenantId]
  const configurations = useScopedQuery({
    scope,
    key: ['source-builds', 'configurations'],
    enabled,
    active,
    realtime: [{ topic: 'source-builds', tenantId }],
    load: (signal) => fetchSourceBuildConfigurations(baseUrl, credential(), tenantId, signal),
  })
  const sources = useScopedQuery({
    scope,
    key: ['git', 'sources'],
    enabled: enabled && readSources,
    active,
    realtime: gitInterests(tenantId, ['git', 'sources']),
    load: (signal) => fetchSourceRepositories(baseUrl, credential(), tenantId, signal),
  })
  return { configurations, sources }
}

export function useSourceBuildsManager({
  apiBaseUrl,
  token,
  tenantId,
  webServiceId,
  enabled,
  canWrite,
  readSources = true,
}: Options) {
  const [visited, setVisited] = useState(enabled)
  if (enabled && !visited) setVisited(true)
  const scope = useApiScope({ baseUrl: apiBaseUrl, token, tenantId })
  const { configurations, sources } = useSourceReads(
    { baseUrl: apiBaseUrl, token, tenantId },
    { enabled: visited, readSources, active: enabled },
  )
  const jobs = useSourceBuildJobs({ baseUrl: apiBaseUrl, token, tenantId }, webServiceId, {
    enabled: visited,
    active: enabled,
  })
  const mutation = useScopedMutation(`${scope.identity}:${webServiceId}:source-builds:${canWrite}`)
  const [actionStatus, setActionStatus] = useState<LoadStatus>('idle')
  const visibleJobs = jobs.resource?.items ?? []
  const hasActiveBuild = Boolean(jobs.running)

  const setRead = async <T>(queryKey: readonly unknown[], value: T, guard: () => void) => {
    await scope.session.client.cancelQueries({ queryKey, exact: true })
    guard()
    scope.session.client.setQueryData(queryKey, { value, identity: JSON.stringify(queryKey) })
  }
  const action = async <T>(
    run: () => Promise<T>,
    accepted: (value: T, guard: () => void) => Promise<void>,
  ) => {
    if (!canWrite) throw new Error('Your tenant access cannot change source builds.')
    let guard = () => {}
    const value = await mutation.run(
      async (signal) => {
        guard = () => {
          if (signal.aborted || !scope.isCurrent()) throw new DOMException('Aborted', 'AbortError')
        }
        guard()
        setActionStatus('loading')
        const value = await run()
        guard()
        return value
      },
      async (value) => {
        guard()
        await accepted(value, guard)
        guard()
        if (!scope.isCurrent()) return
        setActionStatus('success')
        await invalidateWebServiceState(scope, [['git', 'sources']])
      },
    )
    if (!scope.isCurrent() || value === undefined) throw new DOMException('Aborted', 'AbortError')
    return value
  }
  const configs = configurations.resource ?? []
  return {
    configurations: configs,
    sourceRepositories: sources.resource ?? [],
    jobs: visibleJobs,
    status:
      configurations.status === 'error' || sources.status === 'error'
        ? ('error' as const)
        : configurations.isInitialLoading || sources.isInitialLoading
          ? ('loading' as const)
          : ('success' as const),
    jobsStatus: jobs.status,
    actionStatus: mutation.busy
      ? ('loading' as const)
      : mutation.error
        ? ('error' as const)
        : actionStatus === 'loading'
          ? ('idle' as const)
          : actionStatus,
    error: configurations.error || sources.error,
    jobsError: jobs.error,
    actionError: mutation.error instanceof Error ? mutation.error.message : '',
    clearActionError: mutation.clearError,
    hasActiveBuild,
    buildInProgress: Boolean(jobs.building),
    refresh: () =>
      Promise.all([
        configurations.refresh(),
        ...(readSources ? [sources.refresh()] : []),
        jobs.refresh(),
      ]),
    /** Builds the service from the repository, which this connects to the tenant when it is new there. */
    connect: (
      repository: RepositoryChoice,
      serviceId: string,
      technicalName: string,
      recipe: SourceBuildRecipe,
    ) =>
      action(
        async () => {
          const sourceRepositoryId = await connectRepository(
            { baseUrl: apiBaseUrl, tenantId },
            scope,
            repository,
          )
          return createSourceBuildConfiguration(
            apiBaseUrl,
            { sourceRepositoryId, webServiceId: serviceId, technicalName, recipe },
            scope.credential(),
            tenantId,
          )
        },
        (created: SourceBuildConfiguration, guard) =>
          setRead(
            configurations.queryKey,
            [created, ...configs.filter((item) => item.id !== created.id)],
            guard,
          ),
      ),
    remove: (id: string) =>
      action(
        () =>
          deleteSourceBuildConfiguration(apiBaseUrl, id, scope.credential(), tenantId).then(
            () => id,
          ),
        (removed, guard) =>
          setRead(
            configurations.queryKey,
            configs.filter((item) => item.id !== removed),
            guard,
          ),
      ),
    start: (id: string) =>
      action(
        () => startSourceBuild(apiBaseUrl, id, scope.credential(), tenantId),
        (created: SourceBuildJob, guard) =>
          setRead(
            jobs.queryKey,
            {
              ...(jobs.resource ?? { pageNumber: 1, pageSize: 20, totalCount: 0 }),
              totalCount: (jobs.resource?.totalCount ?? 0) + 1,
              items: [created, ...visibleJobs.filter((item) => item.id !== created.id)],
            },
            guard,
          ),
      ),
    updateRecipe: (id: string, recipe: SourceBuildRecipe) =>
      action(
        () =>
          updateSourceBuildRecipe(
            apiBaseUrl,
            id,
            { recipe, expectedRevision: configs.find((item) => item.id === id)!.revision },
            scope.credential(),
            tenantId,
          ),
        (updated: SourceBuildConfiguration, guard) =>
          setRead(
            configurations.queryKey,
            configs.map((item) => (item.id === updated.id ? updated : item)),
            guard,
          ),
      ),
  }
}
export type SourceBuildsManager = ReturnType<typeof useSourceBuildsManager>
