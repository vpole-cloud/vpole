// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

interface ConnectedResource {
  resourceType: string
  resourceId: string
  /** Null when the resource is no longer registered. */
  name: string | null
}

/** Until when the deleted ends of a connection can be restored; null for an end that is not deleted. */
export interface ConnectionSuspension {
  sourceRestorableUntilUtc: string | null
  destinationRestorableUntilUtc: string | null
}

export interface ResourceDeletionConnection {
  id: string
  name: string
  source: ConnectedResource
  destination: ConnectedResource
}

/** The connections that a restore could not open, because the endpoint that they used does not exist any more. */
export interface LostConnections {
  visible: ResourceDeletionConnection[]
  /** Connections with a resource group that the user may not read. */
  hiddenCount: number
}

/** The connections that deleting a resource closes. */
export interface ResourceDeletionConnections {
  /** Send it back with the deletion; it covers the hidden connections too. Null when there are none. */
  confirmation: string | null
  visible: ResourceDeletionConnection[]
  /** Connections with a resource group that the user may not read. */
  hiddenCount: number
}
