// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import type { ResourceRegistration } from '../../types'
import { fetchResourceObservations } from '../operations/api'
import {
  deploymentStatus,
  observedStatus,
  type DeploymentStatus,
} from '../operations/deploymentStatus'

/** The most deployments that one read observes. */
export const observedLimit = 50
/** The shortest time between two reads that changed deployments ask for. */
const rereadAfter = 10000
/** Without a newer answer, an observation says nothing about the present after this time. */
const staleAfter = 150000

/**
 * The erasure of a SeaweedFS reports each wait for one of its steps as a failed attempt. When all is well it can reach
 * the number that the console warns from. #500 gives such a wait its own state.
 */
const isErasingSeaweedFS = ({ resourceTypeId, deployment }: ResourceRegistration) =>
  resourceTypeId === 'pole/seaweedfs' && deployment?.desiredOperation === 'Delete'

const startedNow = (changes: string) => ({ changes, startedAt: Date.now() })
const deleted: DeploymentStatus = { kind: 'normal', label: 'Deleted', tone: 'neutral' }
/** The list of a group has room only for a part of its words. */
export const erasing: DeploymentStatus = {
  kind: 'normal',
  label: 'Deleted, its data is being erased',
  tone: 'neutral',
}
const updating: DeploymentStatus = { kind: 'normal', label: 'Updating', tone: 'info' }

/**
 * The states of up to 50 resources, observed together: once a minute and soon after a deployment changed.
 * Without an observation a deployed resource stays "Deployed", which says nothing about its instances. A deleted
 * resource is not observed: nothing of it has to run.
 */
export function useResourceStates({
  groupId,
  view,
  resources,
  rank,
  enabled = true,
  refreshResources,
}: {
  groupId: string
  /** Names the list that shows the states. Another page of a list is another view and is read at once. */
  view: string
  resources: readonly ResourceRegistration[]
  /** The resources with the highest number are observed when there are too many of them. */
  rank?: (resource: ResourceRegistration) => number
  enabled?: boolean
  /** Reads the resources again, when an observation belongs to a newer configuration than theirs. */
  refreshResources: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const now = useNow(enabled)
  const running = resources.flatMap((resource) =>
    resource.deployment &&
    resource.deployment.desiredOperation !== 'Delete' &&
    !resource.keptUntilUtc
      ? [{ resource, deployment: resource.deployment }]
      : [],
  )
  const observed = (
    rank && running.length > observedLimit
      ? [...running].sort((one, other) => rank(other.resource) - rank(one.resource))
      : running
  ).slice(0, observedLimit)
  // The periodic check of an unchanged deployment raises only its revision, so that is no change here.
  const changes = observed
    .map(
      ({ deployment }) =>
        `${deployment.deploymentId}:${deployment.desiredGeneration}:${deploymentStatus(deployment).label}`,
    )
    .sort()
    .join()
  const lastRead = useRef<{ changes: string; startedAt: number } | null>(null)
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    // Without the IDs: an added or removed resource must neither hide the known states nor read at once.
    key: ['resource-groups', 'states', groupId, view],
    enabled: enabled && observed.length > 0,
    interval: 60000,
    // No topic announces a change of these pods, but a hidden tab does not read.
    realtime: [],
    resourceGroupId: groupId,
    load: (signal) => {
      lastRead.current = startedNow(changes)
      return fetchResourceObservations(
        api.baseUrl,
        inOrder(),
        origin.credential(),
        api.tenantId,
        signal,
      )
    },
  })
  const { refresh, updatedAt } = read
  const answers = !read.failure && now - updatedAt < staleAfter ? read.resource : null
  const observationOf = ({ deployment }: ResourceRegistration) => {
    const answer = answers?.find((item) => item.deploymentId === deployment?.deploymentId)
    return answer?.observation.kind === 'Observed' &&
      answer.desiredGeneration === deployment?.desiredGeneration
      ? answer.observation
      : null
  }
  const isAhead = ({ deployment }: ResourceRegistration) =>
    Boolean(
      deployment &&
      answers?.some(
        (item) =>
          item.deploymentId === deployment.deploymentId &&
          item.desiredGeneration > deployment.desiredGeneration,
      ),
    )
  const statusOf = (resource: ResourceRegistration): DeploymentStatus | null => {
    if (resource.keptUntilUtc) {
      // A stop or an erasure that keeps failing needs somebody: the resource can go on running.
      const stop = resource.deployment && deploymentStatus(resource.deployment)
      if (stop?.kind === 'failed' || (stop?.tone === 'warning' && !isErasingSeaweedFS(resource)))
        return {
          ...stop,
          label:
            resource.deployment?.desiredOperation === 'Delete'
              ? 'Deleted, not erased'
              : 'Deleted, not stopped',
        }
      return Date.parse(resource.keptUntilUtc) > now ? deleted : erasing
    }
    if (!resource.deployment) return null
    const status = observedStatus(resource.deployment, observationOf(resource))
    return isAhead(resource) && deploymentStatus(resource.deployment).label === 'Deployed'
      ? updating
      : status
  }
  /** The server reads the first ones first, so with a slow cluster those that need attention are answered. */
  const inOrder = () => {
    const urgency = ({ resource, deployment }: (typeof observed)[number]) =>
      deploymentStatus(deployment).label !== 'Deployed'
        ? 2
        : statusOf(resource)?.tone === 'danger'
          ? 0
          : 1
    return [...observed]
      .sort(
        (one, other) =>
          urgency(one) - urgency(other) || (rank ? rank(other.resource) - rank(one.resource) : 0),
      )
      .map(({ deployment }) => deployment.deploymentId)
  }

  useEffect(() => {
    if (!lastRead.current || lastRead.current.changes === changes) return
    const wait = lastRead.current.startedAt + rereadAfter - Date.now()
    const timer = window.setTimeout(() => void refresh(), Math.max(0, wait))
    return () => window.clearTimeout(timer)
    // A read that started before the change can end after it, so its end is checked too.
  }, [changes, refresh, updatedAt])

  const ahead = resources.some(isAhead)
  useEffect(() => {
    if (ahead) void refreshResources()
  }, [ahead, updatedAt, refreshResources])

  return { read, observationOf, statusOf }
}
