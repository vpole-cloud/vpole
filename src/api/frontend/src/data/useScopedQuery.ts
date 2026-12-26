// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { ApiError } from '../api/transport'
import type { LoadStatus } from '../types'
import { scopedQueryKey, useQuerySession, type ScopedQueryData } from './querySession'
import { useRealtime, useRealtimeInterest } from '../realtime/context'
import { usePageVisible } from '../realtime/usePageVisible'
import type { RealtimeSubscription } from '../realtime/types'

interface Options<T> {
  scope: readonly unknown[]
  key: readonly unknown[]
  load: (signal: AbortSignal) => Promise<T>
  enabled?: boolean
  interval?: number | false
  coveredInterval?: number | false
  keepPrevious?: boolean
  /** How long opening a view may use an earlier answer without reading again, in milliseconds. */
  freshFor?: number
  active?: boolean
  realtime?: readonly RealtimeSubscription[]
  privileged?: boolean
  authorizationScope?: 'tenant' | 'user'
  resourceGroupId?: string | ((value: NoInfer<T>) => string | undefined)
}
export function useScopedQuery<T>({
  scope,
  key,
  load,
  enabled = true,
  interval = false,
  coveredInterval = 60000,
  keepPrevious = false,
  freshFor = 0,
  active = true,
  realtime,
  privileged = false,
  authorizationScope = 'tenant',
  resourceGroupId,
}: Options<T>) {
  const session = useQuerySession()
  const controller = useRealtime()
  const visible = usePageVisible()
  const [baseUrl, ownerId] = scope
  const tenantId = authorizationScope === 'tenant' ? ownerId : undefined
  const allowed =
    (controller?.allowed(baseUrl, tenantId) ?? true) &&
    (!privileged || (controller?.platformAllowed(baseUrl) ?? true))
  const observing = enabled && allowed && (!realtime || (active && visible))
  const covered = useRealtimeInterest(
    controller && !controller.ownsApi(baseUrl) ? undefined : realtime,
    observing,
  )
  const queryKey = scopedQueryKey(session, scope, key)
  const cached = session.client.getQueryData<ScopedQueryData<T>>(queryKey)?.value
  const groupId =
    typeof resourceGroupId === 'function'
      ? cached == null
        ? undefined
        : resourceGroupId(cached)
      : resourceGroupId
  const identity = JSON.stringify(queryKey)
  const parameters = useRef({ identity, load, observing })
  useLayoutEffect(() => {
    parameters.current = { identity, load, observing }
  }, [identity, load, observing])
  const query = useQuery(
    {
      queryKey,
      meta: { privileged, authorizationScope, resourceGroupId: groupId },
      enabled: observing,
      queryFn: async ({ signal }) => {
        if (
          !session.isActive() ||
          (controller &&
            (!controller.allowed(baseUrl, tenantId) ||
              (privileged && !controller.platformAllowed(baseUrl)))) ||
          parameters.current.identity !== identity
        )
          throw new DOMException('Aborted', 'AbortError')
        const value = await parameters.current.load(signal)
        if (!session.isActive() || signal.aborted) throw new DOMException('Aborted', 'AbortError')
        return { value, identity }
      },
      // A previous page is useful only within the same authenticated tenant scope.
      placeholderData: keepPrevious
        ? (previous, previousQuery) =>
            JSON.stringify(previousQuery?.queryKey.slice(0, 3 + scope.length)) ===
            JSON.stringify(queryKey.slice(0, 3 + scope.length))
              ? previous
              : undefined
        : undefined,
      refetchInterval: realtime && observing && covered ? coveredInterval : interval,
      refetchIntervalInBackground: false,
      staleTime: freshFor,
    },
    session.client,
  )
  // A repeated read of a query without data forgets the failure before it. A page or list that shows the
  // failure, such as "not found", would disappear during every background read.
  const [failure, setFailure] = useState<{ identity: string; status?: number; message: string }>()
  const known = failure?.identity === identity ? failure : undefined
  const lastFailure =
    query.error instanceof Error
      ? {
          identity,
          // A read that got no answer says nothing new about the resource.
          status: query.error instanceof ApiError ? query.error.status : known?.status,
          message: query.error.message,
        }
      : // The rows of another page or filter are shown meanwhile, but say nothing about this one.
        query.isSuccess && !query.isPlaceholderData
        ? undefined
        : known
  if (
    lastFailure?.identity !== failure?.identity ||
    lastFailure?.status !== failure?.status ||
    lastFailure?.message !== failure?.message
  )
    setFailure(lastFailure)
  // Opening a view rereads its data. Until then a cached answer may be older than a change made elsewhere.
  const opened = enabled && allowed && (!realtime || active) ? identity : undefined
  const [inherited, setInherited] = useState<{ opened?: string; updatedAt: number }>({
    updatedAt: 0,
  })
  if (inherited.opened !== opened)
    setInherited({
      opened,
      updatedAt: query.data?.identity === identity ? query.dataUpdatedAt : 0,
    })
  const mounted = useRef(false)
  useLayoutEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])
  const refetch = query.refetch
  const refresh = useCallback(async () => {
    if (
      !mounted.current ||
      !session.isActive() ||
      !observing ||
      !parameters.current.observing ||
      parameters.current.identity !== identity ||
      (controller &&
        (!controller.allowed(baseUrl, tenantId) ||
          (privileged && !controller.platformAllowed(baseUrl))))
    )
      return null
    const result = await refetch({ cancelRefetch: false })
    if (
      !mounted.current ||
      !session.isActive() ||
      parameters.current.identity !== identity ||
      result.isError ||
      (controller &&
        (!controller.allowed(baseUrl, tenantId) ||
          (privileged && !controller.platformAllowed(baseUrl))))
    )
      return null
    return result.data?.value ?? null
  }, [observing, identity, refetch, session, controller, baseUrl, tenantId, privileged])
  const refreshAfterWrite = useCallback(async () => {
    if (!mounted.current || !session.isActive() || parameters.current.identity !== identity)
      return null
    await session.client.cancelQueries({ queryKey: JSON.parse(identity), exact: true })
    return refresh()
  }, [identity, refresh, session])
  useEffect(() => {
    if (observing) return
    const queryKey = JSON.parse(identity)
    const cached = session.client.getQueryCache().find({ queryKey, exact: true })
    // Disabling one observer must not cancel a read used by another active consumer.
    if (cached && !cached.isActive()) void session.client.cancelQueries({ queryKey, exact: true })
  }, [observing, identity, session])
  const status: LoadStatus =
    !enabled || !allowed
      ? 'idle'
      : query.isFetching || query.isPending
        ? 'loading'
        : query.isError
          ? 'error'
          : 'success'
  return {
    resource: enabled && allowed ? (query.data?.value ?? null) : null,
    status,
    error: query.error instanceof Error ? query.error.message : '',
    /** The HTTP status with which the server last refused this read. It stays until a read succeeds. */
    errorStatus: enabled && allowed ? lastFailure?.status : undefined,
    /** The message of the last failed read. Unlike `error`, it stays during the next read. */
    failure: enabled && allowed ? (lastFailure?.message ?? '') : '',
    refresh,
    refreshAfterWrite,
    isInitialLoading: enabled && query.isPending,
    isRefreshing: query.isFetching && !query.isPending,
    isCurrent: query.data?.identity === identity,
    /** The data was cached before this view opened, and the read that confirms it still runs. */
    isUnconfirmed:
      query.isFetching && inherited.updatedAt > 0 && inherited.updatedAt === query.dataUpdatedAt,
    updatedAt: query.dataUpdatedAt,
    queryKey,
  }
}
