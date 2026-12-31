// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { readyCluster, unreachableCluster } from '../src/test/platformCluster'
import { deploymentTarget } from '../ui-tests/support/resources'
import type { SandboxState } from './state'

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

/** The cluster of the installation, as a platform administrator reads it. */
export const sandboxCluster = (requirements: SandboxState['requirements']) => {
  const unreachable = requirements === 'failed-check'
  const { health, capabilities, networkPolicy } = unreachable ? unreachableCluster : readyCluster
  const checkedAt = minutesAgo(4)
  return {
    ...deploymentTarget,
    ...readyCluster,
    health: {
      ...health,
      lastCheckedAtUtc: checkedAt,
      lastHealthyAtUtc: unreachable ? minutesAgo(26 * 60) : checkedAt,
    },
    capabilities: { ...capabilities, observedAtUtc: checkedAt },
    acceptsWorkloads: requirements !== 'no-target',
    workloadConfiguration: { revision: 2, ...readyCluster.workloadConfiguration },
    networkPolicy: {
      ...deploymentTarget.networkPolicy,
      ...networkPolicy,
      ...(requirements === 'no-isolation' && unanswered),
    },
  }
}

const unanswered = {
  enforcement: 'Unknown',
  readiness: 'EnforcementRequired',
  reason: 'EnforcementNotEstablished',
  evidenceSource: 'None',
}

/** The cluster right after its connection: nobody has answered about its network policies. */
export const connectedCluster = () => {
  const cluster = sandboxCluster('no-isolation')
  return {
    ...cluster,
    workloadConfiguration: {
      revision: 1,
      ingress: null,
      networkSources: { entries: {} },
      networkDestinations: { entries: {} },
    },
  }
}

export const sandboxStorageClasses = [
  {
    name: 'standard-rwo',
    provisioner: 'csi.example.com',
    isDefault: true,
    reclaimPolicy: 'Delete',
    volumeBindingMode: 'WaitForFirstConsumer',
    allowVolumeExpansion: true,
  },
  {
    name: 'archive-hdd',
    provisioner: 'csi.example.com',
    isDefault: false,
    reclaimPolicy: 'Delete',
    volumeBindingMode: 'WaitForFirstConsumer',
    allowVolumeExpansion: true,
  },
]
