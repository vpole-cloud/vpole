// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { Button } from '../../ui/components'
import { listState, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { BackupListHeader } from './BackupListHeader'
import { useOperationColumns } from './OperationTable'
import { backupPermissions } from './permissions'
import { useBackupClient, useProtection } from './useProtection'

const history: ListKind = {
  one: 'record',
  many: 'records',
  purpose: 'Every copy and every restore appears here when it starts.',
  read: backupPermissions.read,
}

/** Copies and restores of all databases, newest first. */
export function BackupHistoryPage() {
  const { navigation } = useAppServices()
  const { client, scope } = useBackupClient()
  const protection = useProtection()
  // The address holds the cursor of every page up to this one, as in the list of secrets.
  const cursors = new URLSearchParams(navigation.search).getAll('after')
  const cursor = cursors.at(-1)
  const open = (next: string[]) =>
    navigation.setSearch(new URLSearchParams(next.map((value) => ['after', value])))
  const operations = useScopedQuery({
    scope,
    key: ['backups', 'operations', cursor],
    interval: 10000,
    load: (signal) => client.operations(signal, cursor),
  })
  const laterPage = cursors.length > 0
  const nextCursor = operations.resource?.nextCursor
  const state = listState(operations, operations.resource?.items.length ?? 0, { laterPage })
  const columns = useOperationColumns(protection.databases ?? [])
  return (
    <div className="page">
      <BackupListHeader>Copies and restores of all databases, newest first.</BackupListHeader>
      <ResourceList
        kind={history}
        state={state}
        read={operations}
        items={operations.resource?.items ?? []}
        onFirstPage={() => open([])}
        table={{
          label: 'Backup history',
          itemKey: (operation) => operation.id,
          rowTestId: (operation) => `backup-operation-${operation.id}`,
          columns,
        }}
      />
      {(laterPage || (state === 'rows' && nextCursor)) && (
        <nav className="row-actions" aria-label="Pages of the history">
          <Button disabled={!laterPage} onClick={() => open(cursors.slice(0, -1))}>
            Newer
          </Button>
          <span>Page {cursors.length + 1}</span>
          <Button
            disabled={!nextCursor || operations.status === 'error'}
            onClick={() => nextCursor && open([...cursors, nextCursor])}
          >
            Older
          </Button>
        </nav>
      )}
    </div>
  )
}
