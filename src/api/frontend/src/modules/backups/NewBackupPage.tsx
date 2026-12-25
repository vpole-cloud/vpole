// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { CreatePage } from '../../ui/ResourcePage'
import { NewBackupForm } from './BackupForm'
import { backupPermissions } from './permissions'
import { useProtection } from './useProtection'

export function NewBackupPage() {
  const { tenant, navigation } = useAppServices()
  const { databases, read, clusters } = useProtection()
  const failure = read.failure || clusters.failure
  return (
    <CreatePage
      parent={{ label: 'Backups', href: navigation.href('backups') }}
      title="Set up backups"
      description="Regular copies of one database in a storage outside the cluster."
      permission={backupPermissions.write}
    >
      {failure && (
        <Notice tone="error">
          The databases could not be loaded: {failure}{' '}
          <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      <NewBackupForm
        initialDatabase={new URLSearchParams(navigation.search).get('database') ?? ''}
        candidates={
          databases && clusters.resource
            ? databases.filter(
                (item) =>
                  (item.state === 'unprotected' || item.state === 'stopped') &&
                  item.cluster?.lifecycle === 'Active' &&
                  tenant.can(backupPermissions.write, { resourceGroupId: item.resourceGroupId }),
              )
            : null
        }
      />
    </CreatePage>
  )
}
