// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState } from 'react'
import { revealSeaweedFSCredential } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useForgetOnLeave } from '../../hooks/useForgetOnLeave'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { SeaweedFSBucket } from './types'

/**
 * The key of a bucket or, without one, of the administrator, read only when the user asks. The server records
 * each read. The values stay in this state and are forgotten when the reader leaves the page, the tab or the
 * browser. Key the component that uses this by the reader's permissions, so a lost permission forgets them too.
 */
export function useRevealedKey(instanceId: string, bucket: SeaweedFSBucket | null = null) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  const bucketId = bucket?.id ?? null
  const revision = bucket?.revision ?? null
  const { busy, error, run, cancel } = useScopedMutation(
    `${origin.identity}:${instanceId}:${bucketId}`,
  )
  const [shown, setShown] = useState<{
    values: { accessKey: string; secretKey: string }
    revision: number | null
  }>()
  const hide = useCallback(() => {
    cancel()
    setShown(undefined)
  }, [cancel])
  useForgetOnLeave(hide)
  const show = () =>
    void run(
      (signal) =>
        revealSeaweedFSCredential(
          { ...api, token: origin.credential() },
          instanceId,
          bucketId,
          signal,
        ),
      async (values) => {
        if (!origin.isCurrent()) return
        setShown({ values, revision })
        // The read is recorded before the response, so the activity can show it now.
        await origin.invalidate([['audit-records']])
      },
    ).catch(() => {})
  return {
    // A newer version of the bucket may have another key.
    values: shown?.revision === revision ? shown.values : null,
    busy,
    failed: Boolean(error),
    show,
    hide,
  }
}

export type RevealedKey = ReturnType<typeof useRevealedKey>
