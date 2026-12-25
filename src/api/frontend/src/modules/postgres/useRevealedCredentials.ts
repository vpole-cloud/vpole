// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useState } from 'react'
import { fetchPostgresConnectionString } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { PostgresCluster } from '../../types'
import type { PostgresCredentialValues } from './types'

/**
 * The credentials of a database, read only when the user asks. The server records each read. The values
 * stay in this state and are forgotten when the reader leaves the section, the tab or the browser. Key
 * the component that uses this by the reader's permissions, so a lost permission forgets them too.
 */
export function useRevealedCredentials(cluster: PostgresCluster) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  const { busy, error, run, cancel } = useScopedMutation(`${origin.identity}:${cluster.id}`)
  const [shown, setShown] = useState<{ values: PostgresCredentialValues; generation: number }>()
  const hide = useCallback(() => {
    cancel()
    setShown(undefined)
  }, [cancel])
  useEffect(() => {
    const hidden = () => {
      if (document.visibilityState === 'hidden') hide()
    }
    window.addEventListener('blur', hide)
    document.addEventListener('visibilitychange', hidden)
    return () => {
      window.removeEventListener('blur', hide)
      document.removeEventListener('visibilitychange', hidden)
    }
  }, [hide])
  const { status, observedGeneration, desiredGeneration, endpoints } = cluster.placement
  const show = () =>
    void run(
      (signal) =>
        fetchPostgresConnectionString(
          api.baseUrl,
          cluster.id,
          origin.credential(),
          api.tenantId,
          signal,
        ),
      async (value) => {
        if (!origin.isCurrent()) return
        setShown({ values: value, generation: desiredGeneration })
        // The read is recorded before the response, so the activity can show it now.
        await origin.invalidate([['audit-records']])
      },
    ).catch(() => {})
  return {
    // A newer generation may have another password.
    values: shown?.generation === desiredGeneration ? shown.values : null,
    busy,
    error: error instanceof Error ? error.message : '',
    show,
    hide,
    /** The server refuses the read until the wanted configuration is deployed. */
    available:
      status === 'Applied' &&
      observedGeneration === desiredGeneration &&
      endpoints.some((endpoint) => endpoint.kind === 'PostgreSql'),
  }
}

export type RevealedCredentials = ReturnType<typeof useRevealedCredentials>
