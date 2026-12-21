// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** A grant as its tenant's administrators read it. */
export interface ManagedPrivateAccessGrant {
  id: string
  tenantId: string
  subjectUserId: string
  /** The group the resource was in when the grant was issued. */
  resourceGroupId: string
  resourceType: string
  resourceId: string
  /** The resource's current name, or null once it is no longer registered. */
  resourceName: string | null
  resourceDeploymentId: string
  endpointId: string
  createdAtUtc: string
  expiresAtUtc: string
  revoked: boolean
}
