// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend TelemetryPermissions IDs; see shell/permissions.ts.
export const telemetryPermissions = {
  read: groupPermission('pole/telemetry.destinations.read'),
  write: groupPermission('pole/telemetry.destinations.write'),
  delete: groupPermission('pole/telemetry.destinations.delete'),
  /** Choosing the destination for a service or a group, in the group of the destination. */
  use: groupPermission('pole/telemetry.destinations.use'),
  /** Seeing and changing the choice, in the group of the service. */
  readChoice: groupPermission('pole/telemetry.bindings.read'),
  writeChoice: groupPermission('pole/telemetry.bindings.write'),
}
