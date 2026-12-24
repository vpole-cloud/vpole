// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

interface ConnectedResource {
  resourceType: string
  resourceId: string
  /** Null when the resource is no longer registered. */
  name: string | null
}

/** The connections that deleting a resource removes. */
export interface ResourceDeletionConnections {
  /** Send it back with the deletion; it covers the hidden connections too. Null when there are none. */
  confirmation: string | null
  visible: {
    id: string
    name: string
    source: ConnectedResource
    destination: ConnectedResource
  }[]
  /** Connections with a resource group that the user may not read. */
  hiddenCount: number
}
