// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import { ArchiveIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'
import { databaseSections, policyType, storageType } from './pages'

const ProtectionListPage = lazy(() =>
  import('./ProtectionListPage').then((module) => ({ default: module.ProtectionListPage })),
)
const NewBackupPage = lazy(() =>
  import('./NewBackupPage').then((module) => ({ default: module.NewBackupPage })),
)
const DatabaseBackupsPage = lazy(() =>
  import('./DatabaseBackupsPage').then((module) => ({ default: module.DatabaseBackupsPage })),
)
const StorageListPage = lazy(() =>
  import('./StorageListPage').then((module) => ({ default: module.StorageListPage })),
)
const NewStoragePage = lazy(() =>
  import('./NewStoragePage').then((module) => ({ default: module.NewStoragePage })),
)
const StoragePage = lazy(() =>
  import('./StoragePage').then((module) => ({ default: module.StoragePage })),
)
const BackupHistoryPage = lazy(() =>
  import('./BackupHistoryPage').then((module) => ({ default: module.BackupHistoryPage })),
)

export const backupsModule: AppModule = {
  id: 'backups',
  views: [
    {
      id: 'backups',
      label: 'Backups',
      path: '/backups',
      navigation: { group: 'Data', icon: ArchiveIcon },
      component: ProtectionListPage,
      pages: {
        new: NewBackupPage,
        resource: { component: DatabaseBackupsPage, sections: databaseSections },
      },
      access: 'tenant',
    },
    {
      id: 'backup-storage',
      label: 'Backup storage',
      path: '/backups/storage',
      navigation: { within: 'backups' },
      component: StorageListPage,
      pages: {
        new: NewStoragePage,
        resource: { component: StoragePage, sections: [{ id: 'overview', label: 'Overview' }] },
      },
      access: 'tenant',
    },
    {
      id: 'backup-history',
      label: 'Backup history',
      path: '/backups/history',
      navigation: { within: 'backups' },
      component: BackupHistoryPage,
      access: 'tenant',
    },
  ],
  resourceTypes: [
    { id: storageType, label: 'Backup storage', viewId: 'backup-storage' },
    { id: policyType, label: 'Backup policy', viewId: 'backups' },
  ],
}
