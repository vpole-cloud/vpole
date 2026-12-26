// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import type { ObservedPods } from '../operations/useObservedPods'
import type { RolloutNow } from './changeModel'
import type { WebService } from './types'

export const rolloutNow = (service: WebService, pods: ObservedPods | null): RolloutNow => ({
  revision: service.activeRevision,
  placement: service.placement,
  observed: pods?.current ?? null,
})

/**
 * Deployments and the service are read separately. When one of them already knows a newer release, the
 * other is read again at once instead of at its next interval.
 */
export function useSameRelease(
  { activeRevision }: WebService,
  /** The current release among the deployments on the page, when it is there. */
  shown: number | undefined,
  refreshShown: () => Promise<unknown>,
  refreshService: () => Promise<unknown>,
) {
  useEffect(() => {
    if (shown === undefined || shown === activeRevision) return
    void (shown > activeRevision ? refreshService() : refreshShown())
  }, [shown, activeRevision, refreshShown, refreshService])
}
