// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { StatusBadge, type StatusTone } from '../../ui/components'
import type { ProtectedDatabase } from './protection'
import { failureText, formatMoment, operationKinds } from './texts'
import type { BackupOperation } from './types'

const states: Record<BackupOperation['state'], { label: string; tone: StatusTone }> = {
  Pending: { label: 'Waiting', tone: 'info' },
  Running: { label: 'Running', tone: 'info' },
  Succeeded: { label: 'Done', tone: 'done' },
  Failed: { label: 'Failed', tone: 'danger' },
  Interrupted: { label: 'Interrupted', tone: 'danger' },
}

/** The columns of a history; the page of one database leaves its name out. */
export function useOperationColumns(
  /** Null while they are not known. */
  databases: readonly ProtectedDatabase[] | null,
  withDatabase = true,
) {
  const { navigation } = useAppServices()
  const sourceOf = (operation: BackupOperation) =>
    databases?.find((item) =>
      [item.current, ...item.retired].some((archive) => archive?.id === operation.archiveId),
    )
  return [
    ...(withDatabase
      ? [
          {
            id: 'database',
            label: 'Database',
            render: (operation: BackupOperation) => {
              const source = sourceOf(operation)
              return source ? (
                <a href={navigation.href('backups', source.id)}>{source.name}</a>
              ) : databases ? (
                'Copies removed from vPole'
              ) : (
                '—'
              )
            },
          },
        ]
      : []),
    {
      id: 'kind',
      label: 'What',
      render: (operation: BackupOperation) => (
        <>
          {operationKinds[operation.kind]}
          {operation.targetTime && (
            <p className="field__hint">To {formatMoment(operation.targetTime)}</p>
          )}
        </>
      ),
    },
    {
      id: 'state',
      label: 'Result',
      render: (operation: BackupOperation) => {
        const { label, tone } = states[operation.state]
        const source = sourceOf(operation)
        return (
          <>
            <StatusBadge tone={tone}>{label}</StatusBadge>
            {operation.failureCode && (
              <p className="field__hint">
                {failureText(operation.failureCode)} <code>{operation.failureCode}</code>
              </p>
            )}
            {operation.state === 'Succeeded' && operation.newResourceId && source && (
              <p className="field__hint">
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: source.resourceType,
                    resourceId: operation.newResourceId,
                  })}
                >
                  Open the new database
                </a>
              </p>
            )}
          </>
        )
      },
    },
    {
      id: 'started',
      label: 'Started',
      render: (operation: BackupOperation) => formatMoment(operation.createdAt),
    },
  ]
}
