// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from './types'
import type { ObservedPods } from './useObservedPods'

/** The restarts of the observed pods, as a value of a list of facts. */
export const restarts = (pods: ObservedPods) =>
  pods.current ? pods.current.pods.reduce((total, pod) => total + pod.restartCount, 0) : 'Unknown'

/** The compute that one instance gets. */
export const computeText = ({
  displayName,
  requests,
}: Pick<ResourcePlacement['compute'], 'displayName' | 'requests'>) =>
  `${displayName}: ${requests.cpuMillis} mCPU, ${requests.memoryMi} MiB`
