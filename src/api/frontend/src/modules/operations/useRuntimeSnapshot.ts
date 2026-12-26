// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useState } from 'react'
import { ApiError } from '../../api/transport'
import type { ScopedQueryData } from '../../data/querySession'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useRealtime } from '../../realtime/context'
import { useAppServices } from '../../shell/AppContext'
import type {
  ResourceDeploymentDiagnostics,
  ResourceDeploymentObservation,
  ResourcePlacement,
} from './types'
import { fetchResourceDiagnostics, fetchResourceObservation } from './api'
import { runtimeInterests } from './runtimeRealtime'
import type { RuntimeContext } from '../../realtime/runtimeContext'

interface Identity {
  placement: ResourcePlacement
  resourceType?: string
  resourceId?: string
  active: boolean
}
interface Read<T> {
  /** Null while hints overtook every read so far. */
  snapshot: T | null
  epoch?: number
}
/** A snapshot older than this says nothing about the present. */
const staleAfter = 45000
type Snapshot = ResourceDeploymentObservation | ResourceDeploymentDiagnostics

function useSnapshot<T extends Snapshot>(
  key: readonly unknown[],
  { placement, resourceType, resourceId, active }: Identity,
  load: (
    base: string,
    id: string,
    token: string | undefined,
    tenantId: string | undefined,
    signal: AbortSignal,
  ) => Promise<T>,
  diagnostics: boolean,
) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const controller = useRealtime()
  const realtime = runtimeInterests(api.tenantId, resourceType, placement.deploymentId)
  const context: RuntimeContext | undefined =
    realtime.length && controller?.ownsApi(api.baseUrl)
      ? {
          tenantId: api.tenantId!,
          deploymentId: placement.deploymentId,
          revision: placement.deploymentRevision ?? 1,
          generation: placement.desiredGeneration,
        }
      : undefined
  const query = useScopedQuery<Read<T>>({
    scope: [api.baseUrl, api.tenantId],
    key,
    active,
    realtime,
    interval: 20000,
    coveredInterval: 30000,
    load: async (signal) => {
      const started = context ? controller!.beginObservationRead(api.baseUrl, context) : undefined
      const snapshot = await load(
        api.baseUrl,
        placement.deploymentId,
        origin.credential(),
        api.tenantId,
        signal,
      )
      // This response belongs to the shared query, which can outlive its initiating
      // observer. Session, authorization and context fences still protect the cache.
      if (
        signal.aborted ||
        !origin.session.isActive() ||
        (controller &&
          (!controller.allowed(api.baseUrl, api.tenantId) ||
            (origin.privileged && !controller.platformAllowed(api.baseUrl))))
      )
        throw new DOMException('Aborted', 'AbortError')
      const same =
        snapshot.deploymentId === placement.deploymentId &&
        snapshot.deploymentRevision === (placement.deploymentRevision ?? 1) &&
        snapshot.desiredGeneration === placement.desiredGeneration
      const detail = snapshot as ResourceDeploymentDiagnostics
      if (
        !same ||
        (diagnostics && (detail.resourceType !== resourceType || detail.resourceId !== resourceId))
      )
        throw new ApiError(
          diagnostics
            ? 'This deployment changed. Refresh operations before opening runtime diagnostics.'
            : 'This deployment changed, so its earlier state is not shown.',
          409,
        )
      if (!Number.isFinite(Date.parse(snapshot.checkedAtUtc)))
        throw new ApiError('Runtime state response is unavailable. Refresh to reconnect.', 502)
      if (
        context &&
        !controller!.acceptObservationRead(
          api.baseUrl,
          context,
          started!,
          snapshot.observationVersion,
          signal,
        )
      ) {
        // A hint overtook this read, and another read follows. The server did answer, so this is no
        // failure, but the answer is no news either: the last accepted one stays, with its own age.
        const accepted = origin.session.client.getQueryData<ScopedQueryData<Read<T>>>(
          origin.key(key),
        )
        return accepted?.value ?? { snapshot: null }
      }
      return { snapshot, epoch: started?.epoch }
    },
  })
  const resource = query.resource?.snapshot ?? null
  const state = context ? controller!.observationReadState(api.baseUrl, context) : undefined
  const snapshotCurrent = Boolean(
    resource &&
    query.status !== 'error' &&
    (!state ||
      (query.resource?.epoch === state.epoch &&
        (resource.observationVersion == null
          ? state.floor === 0
          : resource.observationVersion >= state.floor))),
  )
  const stale = useStale(resource?.checkedAtUtc, active)
  const refresh = query.refresh
  const refreshSnapshot = useCallback(async () => (await refresh())?.snapshot ?? null, [refresh])
  return {
    ...query,
    resource,
    status: query.resource && !resource ? ('loading' as const) : query.status,
    /** Nothing newer is known: only such a snapshot may decide an action. */
    snapshotCurrent,
    /**
     * Good enough to show. A hint says that something changed, not that the last snapshot was wrong, so
     * it stays while the next read runs. A failed read or its age ends it.
     */
    presentable: Boolean(resource) && !query.error && !stale,
    refresh: refreshSnapshot,
  }
}
/** Whether the snapshot is too old. Its own timer ends it, also when no read ever answers again. */
function useStale(checkedAtUtc: string | undefined, active: boolean) {
  const now = useNow(active)
  const [expired, setExpired] = useState<string>()
  useEffect(() => {
    if (!active || !checkedAtUtc) return
    const left = Date.parse(checkedAtUtc) + staleAfter - Date.now()
    const timer = window.setTimeout(() => setExpired(checkedAtUtc), Math.max(0, left))
    return () => window.clearTimeout(timer)
  }, [active, checkedAtUtc])
  return Boolean(
    checkedAtUtc && (expired === checkedAtUtc || now - Date.parse(checkedAtUtc) > staleAfter),
  )
}
export function useRuntimeObservation(identity: Identity) {
  const { placement } = identity
  return useSnapshot(
    [
      'health',
      placement.deploymentId,
      placement.deploymentRevision ?? 1,
      placement.desiredGeneration,
    ],
    identity,
    fetchResourceObservation,
    false,
  )
}
export function useRuntimeDiagnostics(identity: Identity) {
  const { placement, resourceType, resourceId } = identity
  return useSnapshot(
    [
      'runtime-discovery',
      placement.deploymentId,
      resourceType,
      resourceId,
      placement.deploymentRevision ?? 1,
      placement.desiredGeneration,
    ],
    identity,
    fetchResourceDiagnostics,
    true,
  )
}
