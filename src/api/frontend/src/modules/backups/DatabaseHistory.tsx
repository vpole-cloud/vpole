// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { EmptyState } from '../../ui/components'
import { listState, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { useOperationColumns } from './OperationTable'
import type { ProtectedDatabase } from './protection'
import { useProtection } from './useProtection'

const history: ListKind = {
  one: 'record',
  many: 'records',
  purpose: 'Every copy and every restore of this database appears here when it starts.',
}

/** The operations of one database among the newest of the tenant; the API has no filter for it. */
export function DatabaseHistory({ database }: { database: ProtectedDatabase }) {
  const { navigation } = useAppServices()
  const { operations } = useProtection()
  const archives = new Set(
    [database.current, ...database.retired].flatMap((archive) => archive?.id ?? []),
  )
  const items = (operations.resource?.items ?? []).filter((item) => archives.has(item.archiveId))
  const columns = useOperationColumns([database], false)
  const state = listState(operations, items.length)
  const older = Boolean(operations.resource?.nextCursor)
  return (
    <>
      {state === 'nothing' && older ? (
        <EmptyState title={`None of the newest records is about ${database.name}.`} />
      ) : (
        <ResourceList
          kind={history}
          state={state}
          read={operations}
          items={items}
          plain
          table={{
            label: `Backup history of ${database.name}`,
            itemKey: (operation) => operation.id,
            rowTestId: (operation) => `backup-operation-${operation.id}`,
            columns,
          }}
        />
      )}
      {older && (
        <p className="field__hint">
          Only the newest records of the tenant are searched here.{' '}
          <a href={navigation.href('backup-history')}>Open the whole history</a>
        </p>
      )}
    </>
  )
}
