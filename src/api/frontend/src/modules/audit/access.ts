// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** The server decides; this only hides a view the reader's tenant role would be refused. */
export const canReadTenantActivity = (role: string | undefined) =>
  role === 'Owner' || role === 'Admin'
