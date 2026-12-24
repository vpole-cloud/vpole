// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { lazy } from 'react'
import { ArchiveIcon } from '../../ui/icons'
import type { AppModule } from '../../shell/contracts'

const BackupsView = lazy(() =>
  import('./BackupsView').then((module) => ({ default: module.BackupsView })),
)

export const backupsModule: AppModule = {
  id: 'backups',
  views: [
    {
      id: 'backups',
      label: 'Backups',
      path: '/backups',
      navigation: { group: 'Data', icon: ArchiveIcon },
      component: BackupsView,
      access: 'tenant',
    },
  ],
  resourceTypes: [
    { id: 'pole/backup-destination', label: 'Backup destination', viewId: 'backups' },
    { id: 'pole/backup-policy', label: 'Backup policy', viewId: 'backups' },
  ],
}
