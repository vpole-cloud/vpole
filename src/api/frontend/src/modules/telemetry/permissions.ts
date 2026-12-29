// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend TelemetryPermissions IDs; see shell/permissions.ts.
export const telemetryPermissions = {
  read: groupPermission('pole/telemetry.destinations.read'),
  write: groupPermission('pole/telemetry.destinations.write'),
  delete: groupPermission('pole/telemetry.destinations.delete'),
}
