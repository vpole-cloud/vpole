// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Cluster } from '../modules/cluster/types'

const allowed = {
  canGet: true,
  canCreate: true,
  canUpdate: true,
  canPatch: true,
  canDelete: true,
}

/** The one cluster while it takes new workloads. It has more sources and destinations than a page edits. */
export const readyCluster: Cluster = {
  id: 'target-1',
  technicalName: 'primary',
  displayName: 'Primary cluster',
  clusterIdentity: 'kubernetes:kube-system:5b0c1f6e-2d47-4a7e-9c35-0f8f1f2a7d11',
  connection: { kind: 'Kubeconfig', version: 3 },
  health: {
    status: 'Healthy',
    lastCheckedAtUtc: '2026-11-01T09:00:00Z',
    lastHealthyAtUtc: '2026-11-01T09:00:00Z',
    failureCode: null,
    failureMessage: null,
  },
  capabilities: {
    isKnown: true,
    kubernetesVersion: 'v1.34.1',
    namespace: allowed,
    networkPolicy: allowed,
  },
  workloadConfiguration: {
    ingress: {
      ingressClassName: 'traefik',
      clusterIssuerName: 'letsencrypt',
      publicBaseDomain: 'apps.example.com',
    },
    networkSources: {
      entries: {
        'public-ingress': {
          kind: 'Pod',
          namespace: 'kube-system',
          podLabels: { 'app.kubernetes.io/name': 'traefik' },
        },
        'postgres/operator': {
          kind: 'Pod',
          namespace: 'cnpg-system',
          podLabels: { 'app.kubernetes.io/name': 'cloudnative-pg' },
        },
        'telemetry/collector': { kind: 'Cidr', cidr: '192.0.2.0/24' },
      },
    },
    networkDestinations: {
      entries: {
        'backup-storage': { kind: 'Cidr', cidrs: ['198.51.100.7/32'], ports: [443] },
        'telemetry/collector': {
          kind: 'Pod',
          namespace: 'telemetry',
          podLabels: { app: 'collector' },
          ports: [4317],
        },
      },
    },
  },
  networkPolicy: {
    enforcement: 'Supported',
    readiness: 'EnforcementAttested',
    reason: 'OperatorAttestedSupported',
    overrideEnabled: false,
    enforcedFromPodStart: false,
  },
  revision: 5,
  enabled: true,
  acceptsWorkloads: true,
  isDefault: true,
  deletionRequestedAtUtc: null,
}

/** A check that did not reach the cluster: its permissions are unknown, and the server admits nothing new. */
export const unreachableCluster: Cluster = {
  ...readyCluster,
  health: {
    ...readyCluster.health,
    status: 'Degraded',
    failureCode: 'ConnectionTimeout',
    failureMessage: 'The Kubernetes API validation timed out.',
  },
  capabilities: {
    isKnown: false,
    kubernetesVersion: null,
    namespace: {
      canGet: false,
      canCreate: false,
      canUpdate: false,
      canPatch: false,
      canDelete: false,
    },
    networkPolicy: {
      canGet: false,
      canCreate: false,
      canUpdate: false,
      canPatch: false,
      canDelete: false,
    },
  },
  networkPolicy: {
    ...readyCluster.networkPolicy,
    readiness: 'EnforcementRequired',
    reason: 'WriterPermissionsMissing',
  },
}
