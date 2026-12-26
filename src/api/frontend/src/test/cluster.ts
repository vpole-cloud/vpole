// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Cluster } from '../types'

/** The answer of `GET /api/v1/cluster` when new applications are possible. */
export const openCluster: Cluster = {
  acceptsWorkloads: true,
  publicAccess: true,
  publicBaseDomain: 'apps.test',
  networkPolicy: 'EnforcementAttested',
}

/** The same cluster during a pause, for whichever cause. */
export const pausedCluster: Cluster = {
  ...openCluster,
  acceptsWorkloads: false,
  networkPolicy: null,
}
