// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export type LoadStatus = 'idle' | 'loading' | 'success' | 'error'

export type TenantRole = 'Owner' | 'Admin' | 'Member' | 'Viewer'

export interface Tenant {
  id: string
  name: string
  /** The tenant-wide role, or null for a member of selected resource groups only. */
  role: TenantRole | null
  isDefault: boolean
}

/**
 * The caller's effective permissions in one tenant, from `GET /api/v1/tenants/{tenantId}/access`.
 * `tenant` holds the permission IDs checked without a group; `resourceGroups.all` holds ResourceGroup-scoped IDs
 * granted in every group and `resourceGroups.groups` those granted in one group.
 */
export interface TenantAccess {
  tenantId: string
  role: TenantRole | null
  tenant: string[]
  resourceGroups: { all: string[]; groups: Record<string, string[]> }
}

export interface ResourceRegistration {
  registrationId: string
  resourceId: string
  resourceTypeId: string
  /** Names the resource together with its name in a request; null for a type that has no kind. */
  kind: string | null
  displayName: string
  owningPluginId?: string | null
  createdAtUtc: string
  updatedAtUtc: string
  /** Null without a deployment or with several, and for a reader who may not see deployments of the group. */
  deployment: ResourceDeploymentState | null
}

/** How far the configuration of a resource reached its cluster. */
export interface ResourceDeploymentState {
  deploymentId: string
  deploymentRevision: number
  isolationScopeId: string
  desiredOperation: 'Apply' | 'Delete'
  status: string
  failureCode: string | null
  desiredGeneration: number
  observedGeneration: number
  failedAttempts: number
  retryable: boolean
  retryNotBeforeUtc: string | null
}

export interface ComputeProfileSummary {
  profile: {
    computeProfileId: string
  }
  displayName: string
  requests: {
    cpuMillis: number
    memoryMi: number
  }
  limits: {
    cpuMillis: number
    memoryMi: number
  }
  extendedResources: Array<{
    name: string
    quantity: number
  }>
}

export interface AvailableDeploymentTarget {
  id: string
  technicalName: string
  displayName: string
  workloadConfigurationRevision: number
  hasPublicIngress: boolean
  publicBaseDomain?: string | null
}

/** What a tenant may know about the cluster. */
export interface Cluster {
  /** False for every cause of a pause; the cause is for platform administrators. */
  acceptsWorkloads: boolean
  publicAccess: boolean
  publicBaseDomain: string | null
  /** Null during a pause. Then the state is unknown; it does not mean that isolation is missing. */
  networkPolicy: 'EnforcementRequired' | 'EnforcementAttested' | 'IsolationNotEnforced' | null
}

export interface AvailableComputeProfile {
  id: string
  technicalName: string
  displayName: string
  description: string
  resources: {
    requests: {
      cpuMillis: number
      memoryMi: number
    }
    limits: {
      cpuMillis: number
      memoryMi: number
    }
  }
  architecture: string
  extendedResources: Array<{
    name: string
    quantity: number
  }>
  isDefault: boolean
  revision: number
}

export interface PaginatedResponse<T> {
  items: T[]
  totalCount: number
  pageNumber: number
  pageSize: number
}

export type PoleResourceType = string
