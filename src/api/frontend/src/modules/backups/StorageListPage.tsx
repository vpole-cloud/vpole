// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { BackupListHeader } from './BackupListHeader'
import { backupPermissions } from './permissions'
import { storageLocation } from './texts'
import { StorageUsers } from './StorageUsers'
import { useDestinations, useProtection } from './useProtection'

const storages = {
  one: 'storage',
  many: 'storages',
  purpose: 'Backups go to an S3 bucket that you choose, outside the cluster.',
  read: backupPermissions.read,
  create: {
    label: 'Connect storage',
    verb: 'connect',
    permission: backupPermissions.write,
    context: inAnyGroup,
  },
} satisfies ListKind

export function StorageListPage() {
  const { tenant, navigation } = useAppServices()
  const destinations = useDestinations()
  const { databases, read } = useProtection()
  const state = listState(destinations, destinations.resource?.length ?? 0)
  const createHref = navigation.href('backup-storage', 'create')
  return (
    <div className="page">
      <BackupListHeader
        actions={
          showsListTools(state, destinations) &&
          mayCreate(tenant, storages) && (
            <a className="button button--primary" href={createHref}>
              {storages.create.label}
            </a>
          )
        }
      >
        The S3 buckets that keep the copies. vPole writes to them and never deletes the bucket.
      </BackupListHeader>
      <ResourceList
        kind={storages}
        state={state}
        read={destinations}
        items={destinations.resource ?? []}
        create={{ href: createHref }}
        table={{
          label: 'Backup storage',
          itemKey: (item) => item.id,
          rowTestId: (item) => `backup-destination-${item.id}`,
          columns: [
            {
              id: 'name',
              label: 'Storage',
              render: (item) => (
                <>
                  <a href={navigation.href('backup-storage', item.id)}>{item.name}</a>
                  {item.gitOps && <p className="field__hint">Managed by Git</p>}
                </>
              ),
            },
            {
              id: 'location',
              label: 'Location',
              render: (item) => <code>{storageLocation(item)}</code>,
            },
            {
              id: 'users',
              label: 'Keeps copies of',
              render: (item) =>
                databases ? (
                  <StorageUsers storageId={item.id} databases={databases} />
                ) : read.failure ? (
                  'Not known'
                ) : (
                  'Loading…'
                ),
            },
          ],
        }}
      />
    </div>
  )
}
