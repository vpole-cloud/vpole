// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'
import type { ResourcePlacement } from '../../types'

export interface ImageInfo {
  server: string
  name: string
  tag: string
}

/** One check of an instance: exactly one of the three kinds, with the times that the console only keeps. */
export interface ProbeConfig {
  http?: { path: string; port: string } | null
  tcp?: { port: string } | null
  /** The program and its arguments, without a shell. */
  command?: string[] | null
}

export interface PortMapping {
  servicePort: number
  targetPort: string
  protocol: string
  name: string
}

export interface WebService {
  gitOps?: GitOpsStatus | null
  tags?: string[]
  id: string
  name: string
  resourceGroupId: string
  isolationScopeId?: string | null
  activeRevision: number
  /** The version of the service. It moves when the configuration changes, not with every release. */
  configurationRevision: number
  lifecycle?: 'Prepared' | 'AwaitingFirstArtifact' | 'Active' | 'Deleting'
  spec: WebServiceSpec
  exposure: WebServiceExposure
  placement: WebServiceDeployment | null
}

export interface WebServiceExposure {
  mode: 'Private' | 'Public'
  generatedHostnameLabelPrefix: string
}

export interface WebServiceSpec {
  image: ImageInfo | null
  imageAuthority?: {
    mode: 'Direct' | 'UnboundSourceBuild' | 'PendingSourceBuild' | 'DeliveredSourceBuild'
    configurationId: string | null
    jobId: string | null
    generation: number | null
    digest: string | null
  } | null
  config: {
    environmentVariables: Record<string, string>
    /** Empty for a worker: nothing can connect to it. */
    portMappings: PortMapping[]
    connectionEnvironmentReferences?: Record<string, ConnectionEnvironmentReference>
    secretEnvironmentReferences?: Record<string, SecretEnvironmentReference>
  }
  /** Replaces the entrypoint of the image and drops its arguments. */
  command?: string[] | null
  /** Replaces the arguments of the image. */
  args?: string[] | null
  /** Replaces the user of the image. */
  userId?: number | null
  /** A check that is missing does not run. */
  probes: {
    startup?: ProbeConfig | null
    liveness?: ProbeConfig | null
    readiness?: ProbeConfig | null
  }
  autoscaling?: {
    minReplicas: number
    maxReplicas: number
    metric: {
      type: string
      targetAverageUtilization: number
    }
  } | null
  internetAccess: boolean
  /** Off when absent. */
  metrics?: { port: number; path: string } | null
}

export interface ConnectionEnvironmentReference {
  connectionId: string
  /** Null when the connection is gone or the reader may not see it. A write without a name keeps it. */
  connection: string | null
  valueKind: 'Host' | 'Port' | 'Configuration'
  configurationKey?: string | null
}

export interface SecretEnvironmentReference {
  secretId: string
  /** Null when the Secret is gone. */
  secret: string | null
  key: string
}

export interface WebServiceRecoveryResponse {
  id: string
  resourceRevision: number
  releaseId: string
  placement: ResourcePlacement
}

export type WebServiceDeployment = ResourcePlacement
export type {
  DeploymentEndpoint as WebServiceDeploymentEndpoint,
  DeploymentIngress as WebServiceDeploymentIngress,
} from '../operations/types'
