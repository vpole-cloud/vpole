// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ComputeProfileSummary, PaginatedResponse } from '../../types'

export interface DeploymentEndpoint {
  kind: string
  host: string
  port: number
  scheme: string
}

export interface DeploymentIngress {
  ingressClassName: string
  clusterIssuerName: string
  publicBaseDomain?: string | null
  hostnames: string[]
}

export interface ResourcePlacement {
  deploymentId: string
  isolationScopeId?: string | null
  runtimeCellId: string
  desiredGeneration: number
  observedGeneration: number
  status: string
  failureCode?: string | null
  compute: ComputeProfileSummary
  endpoints: DeploymentEndpoint[]
  resourceRevision: number
  fixedReplicas: number
  ingress?: DeploymentIngress | null
  deploymentRevision: number
  desiredOperation: 'Apply' | 'Delete'
  /** Attempts that failed in a row; above zero until one succeeds. */
  failedAttempts: number
  /** The failed operation can be retried by hand now. */
  retryable: boolean
  /** Set only while Pole waits for this time to retry by itself. */
  retryNotBeforeUtc: string | null
}

export interface RuntimeDiagnosticInstance {
  uid: string
  name: string
  phase: string
  ready: boolean
  currentGeneration: boolean
  restartCount: number
  reasons: string[]
  containers: { name: string; kind: 'Application' | 'Init'; previousAvailable: boolean }[]
  containersTruncated: boolean
}

export interface ResourceDeploymentDiagnostics {
  observationVersion?: number | null
  deploymentId: string
  resourceType: string
  resourceId: string
  deploymentRevision: number
  desiredGeneration: number
  checkedAtUtc: string
  diagnostics:
    | { kind: 'Unavailable'; reason: string }
    | {
        kind: 'Available'
        instances: RuntimeDiagnosticInstance[]
        instancesTruncated: boolean
        events: {
          objectKind: string
          objectName: string
          reason: string
          count: number
          lastSeenAtUtc?: string | null
        }[]
        eventsTruncated: boolean
        eventsUnavailableReason?: string | null
      }
}

export interface ResourceEndpointDiscovery {
  resourceType: string
  resourceId: string
  displayName: string
  availability: 'Supported' | 'Unsupported'
  endpoints: {
    id: string
    displayName: string
    protocol: string
    transport: string
    port: number
    configuration: { key: string; displayName: string; value: string }[]
  }[]
  topology: { status: 'NotEvaluated' | 'Eligible' | 'Ineligible'; reasonCode: string | null }
}

export interface ResourceDeploymentOperation {
  deployment: {
    id: string
    resourceType: string
    resourceId: string
    resourceGroupId: string
    placement: ResourcePlacement
    createdAtUtc: string
    updatedAtUtc: string
  }
  resourceDisplayName: string | null
  phase: 'Prepared' | 'Waiting' | 'Accepted' | 'Running' | 'Applied' | 'Failed' | 'Deleted'
  attemptCount: number
  sinceUtc: string
  retryable: boolean
  retryNotBeforeUtc: string | null
  operationGeneration?: number
}

export interface ResourceDeploymentOperationsPage extends PaginatedResponse<ResourceDeploymentOperation> {
  counts: {
    waiting: number
    accepted: number
    running: number
    applied: number
    retrying: number
    failed: number
  }
  checkedAtUtc: string
}

export interface ObservedWorkloadPod {
  name: string
  phase: string
  ready: boolean
  currentGeneration: boolean
  restartCount: number
  reasons: string[]
  /** The release of a web service that the pod runs; null when it is not known. */
  releaseId: string | null
}

export type WorkloadObservation =
  | { kind: 'Unavailable'; reason: string }
  | {
      kind: 'Observed'
      ready: boolean
      rolloutCurrent: boolean
      desiredReplicas: number
      currentReplicas: number
      updatedReplicas: number
      readyReplicas: number
      availableReplicas: number
      podsTruncated: boolean
      pods: ObservedWorkloadPod[]
      events: { reason: string; count: number; lastSeenAtUtc: string | null }[]
      eventsUnavailableReason: string | null
    }

export interface ResourceDeploymentObservation {
  observationVersion?: number | null
  deploymentId: string
  deploymentRevision: number
  desiredGeneration: number
  checkedAtUtc: string
  observation: WorkloadObservation
}

export interface RuntimeLogSelection {
  instanceUid: string
  container: string
  expectedRevision: number
  follow: boolean
  previous: boolean
  tailLines: number
}
export interface RuntimeLogFrame {
  kind: 'Opened' | 'Output' | 'Ended'
  text: string | null
  reason: string | null
  outputBytes: number
}
