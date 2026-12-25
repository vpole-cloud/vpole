// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { CreatePage } from '../../ui/ResourcePage'
import { BackupForm } from './BackupForm'
import { backupPermissions } from './permissions'
import { useProtection } from './useProtection'

export function NewBackupPage() {
  const { tenant, navigation } = useAppServices()
  const { databases } = useProtection()
  const [chosen, setChosen] = useState(new URLSearchParams(navigation.search).get('database') ?? '')
  const candidates = (databases ?? []).filter(
    (item) =>
      !item.policy &&
      item.cluster?.lifecycle === 'Active' &&
      tenant.can(backupPermissions.write, { resourceGroupId: item.resourceGroupId }),
  )
  return (
    <CreatePage
      parent={{ label: 'Backups', href: navigation.href('backups') }}
      title="Set up backups"
      description="Regular copies of one database in a storage outside the cluster."
      permission={backupPermissions.write}
    >
      <BackupForm
        database={candidates.find((item) => item.id === chosen)}
        candidates={candidates}
        onDatabase={setChosen}
      />
    </CreatePage>
  )
}
