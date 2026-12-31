// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import type { LostConnections } from '../data/resourceDeletion'

/**
 * The connections that the last restore on this page could not bring back. They are forgotten when the resource is
 * deleted again, so that a later restore does not show them.
 */
export function useLostConnections({
  lifecycle,
  revision,
}: {
  lifecycle: string
  revision: number
}) {
  const [last, setLast] = useState<{ lost: LostConnections; restored: number } | null>(null)
  const active = lifecycle === 'Active'
  // Right after the restore the page still shows the version that was restored, which is deleted too.
  if (last && !active && revision > last.restored) setLast(null)
  return {
    lost: active && last && last.lost.visible.length + last.lost.hiddenCount > 0 ? last.lost : null,
    /** `restored` is the revision that the restore was sent for. */
    remember: (lost: LostConnections | null, restored: number) =>
      setLast(lost && { lost, restored }),
    forget: () => setLast(null),
  }
}
