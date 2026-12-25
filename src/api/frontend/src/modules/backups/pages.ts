// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppServices } from '../../shell/contracts'

export const policyType = 'pole/backup-policy'
export const storageType = 'pole/backup-destination'

/** The three lists, as their links, headings and breadcrumbs name them. */
export const backupLists = [
  { viewId: 'backups', label: 'Databases', title: 'Backups' },
  { viewId: 'backup-storage', label: 'Storage', title: 'Backup storage' },
  { viewId: 'backup-history', label: 'History', title: 'Backup history' },
] as const

/** The page of one database, whose ID is in the address, also after the database itself is gone. */
export const databaseSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'restore', label: 'Restore' },
  { id: 'configuration', label: 'Configuration' },
  { id: 'history', label: 'History' },
] as const

/** The creation page with a database already selected. */
export const setupHref = (navigation: Pick<AppServices['navigation'], 'href'>, database: string) =>
  `${navigation.href('backups', 'create')}?${new URLSearchParams({ database })}`
