// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

export const functionPermissions = {
  read: groupPermission('pole/functions.read'),
  write: groupPermission('pole/functions.write'),
  delete: groupPermission('pole/functions.delete'),
  logsRead: groupPermission('pole/functions.logs.read'),
}
