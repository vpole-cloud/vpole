// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { useCluster } from '../data/useCluster'
import { Button, Notice } from './components'

/** Says above a creation form that the cluster takes nothing new. The form stays, but is turned off. */
export function ClusterPauseNotice({
  cluster,
  onCheck,
}: {
  cluster: ReturnType<typeof useCluster>
  /** Reads the choices of the form again, together with the cluster. */
  onCheck?: () => void
}) {
  if (!cluster.paused) return null
  return (
    <Notice tone="error">
      <div className="cluster-pause">
        <div>
          <strong>New applications are paused</strong>
          <p>
            The cluster does not take new applications at the moment. What already runs keeps
            running. A platform administrator can see the cause.
          </p>
        </div>
        <Button
          onClick={() => {
            void cluster.refresh()
            onCheck?.()
          }}
        >
          Check again
        </Button>
      </div>
    </Notice>
  )
}
