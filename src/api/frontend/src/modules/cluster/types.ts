// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export type ConnectionKind = 'InCluster' | 'Kubeconfig' | 'ServiceAccount'

/** Pods that may reach something, or an address range. The console edits only one of the named sources. */
export type NetworkSource =
  | { kind: 'Pod'; namespace: string; podLabels: Record<string, string> }
  | { kind: 'Cidr'; cidr: string }
export type NetworkDestination =
  | { kind: 'Pod'; namespace: string; podLabels: Record<string, string>; ports: number[] }
  | { kind: 'Cidr'; cidrs: string[]; ports: number[] }

export interface Ingress {
  ingressClassName: string
  clusterIssuerName: string
  publicBaseDomain: string | null
}

export interface ClusterPermissions {
  canGet: boolean
  canCreate: boolean
  canUpdate: boolean
  canPatch: boolean
  canDelete: boolean
}

/** The cluster as a platform administrator sees it. The API calls it a deployment target. */
export interface Cluster {
  id: string
  technicalName: string
  displayName: string
  clusterIdentity: string
  connection: { kind: ConnectionKind; version: number }
  health: {
    status: 'Unknown' | 'Healthy' | 'Degraded'
    lastCheckedAtUtc: string | null
    lastHealthyAtUtc: string | null
    failureCode: string | null
    failureMessage: string | null
  }
  /** What the last check saw. Nothing is known after a check that did not reach the cluster. */
  capabilities: {
    isKnown: boolean
    kubernetesVersion: string | null
    namespace: ClusterPermissions
    networkPolicy: ClusterPermissions
  }
  workloadConfiguration: {
    ingress: Ingress | null
    networkSources: { entries: Record<string, NetworkSource> }
    networkDestinations: { entries: Record<string, NetworkDestination> }
  }
  networkPolicy: {
    enforcement: 'Unknown' | 'Supported' | 'Unsupported'
    readiness: 'EnforcementRequired' | 'EnforcementAttested' | 'IsolationNotEnforced'
    /** Other values than this one need no words of their own. */
    reason: 'WriterPermissionsMissing' | (string & {})
    overrideEnabled: boolean
    enforcedFromPodStart: boolean
  }
  revision: number
  enabled: boolean
  acceptsWorkloads: boolean
  isDefault: boolean
  deletionRequestedAtUtc: string | null
}

export type ConnectionInput =
  | { kind: 'InCluster' }
  | { kind: 'Kubeconfig'; kubeconfig: string }
  | { kind: 'ServiceAccount'; serverUrl: string; certificateAuthorityData: string; token: string }

/** A write replaces all of it, so `clusterUpdate` fills in what a page does not change. */
export interface UpdateClusterInput {
  displayName: string
  enabled: boolean
  acceptsWorkloads: boolean
  workloadConfiguration: Cluster['workloadConfiguration']
  revision: number
}
export interface ConnectClusterInput extends Omit<UpdateClusterInput, 'revision'> {
  technicalName: string
  connection: ConnectionInput
}
export interface IsolationInput {
  enforcement: 'Supported' | 'Unsupported'
  allowIsolationNotEnforced: boolean
  /** Null keeps the stored answer. */
  enforcedFromPodStart: boolean | null
  revision: number
}
