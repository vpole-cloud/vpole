// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, DataTable, Notice } from '../../ui/components'
import { RelativeTime } from '../../ui/RelativeTime'
import { backupPermissions } from './permissions'
import { formatMoment } from './texts'
import type { BackupArchive } from './types'
import { useCopies } from './useProtection'

const shown = 7

export function CopiesTable({
  archive,
  databaseId,
}: {
  archive: BackupArchive
  databaseId: string
}) {
  const { tenant, navigation } = useAppServices()
  const { catalog, copies } = useCopies(archive)
  const [all, setAll] = useState(false)
  const canRestore = tenant.can(backupPermissions.restore, {
    resourceGroupId: archive.resourceGroupId,
  })
  if (catalog.failure)
    return (
      <Notice tone="error">
        The copies could not be read from the storage: {catalog.failure} This does not mean that
        they are gone. <Button onClick={() => void catalog.refresh()}>Try again</Button>
      </Notice>
    )
  if (!copies) return <p>Reading copies from the storage…</p>
  if (!copies.length) return <p>The storage has no completed copy yet.</p>
  const restoreHref = navigation.href('backups', databaseId, 'restore')
  return (
    <>
      <DataTable
        label={`Copies of ${archive.resourceName}`}
        items={all ? copies : copies.slice(0, shown)}
        itemKey={(copy) => copy.backupId}
        rowTestId={(copy) => `backup-copy-${copy.backupId}`}
        columns={[
          {
            id: 'completed',
            label: 'Completed',
            render: (copy) => formatMoment(copy.completedAt),
          },
          { id: 'age', label: 'Age', render: (copy) => <RelativeTime at={copy.completedAt} /> },
          ...(canRestore
            ? [
                {
                  id: 'restore',
                  label: 'Action',
                  render: (copy: { backupId: string; completedAt: string }) => (
                    <a
                      href={`${restoreHref}?${new URLSearchParams({ from: archive.id, copy: copy.backupId })}`}
                      aria-label={`Restore the copy of ${formatMoment(copy.completedAt)}`}
                    >
                      Restore
                    </a>
                  ),
                },
              ]
            : []),
        ]}
      />
      {copies.length > shown && !all && (
        <Button onClick={() => setAll(true)}>Show all {copies.length} copies</Button>
      )}
    </>
  )
}
