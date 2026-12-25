// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { databasesIn, type ProtectedDatabase } from './protection'

const shown = 5

/** The databases whose copies a storage keeps, also those that no longer copy to it. */
export function StorageUsers({
  storageId,
  databases,
}: {
  storageId: string
  databases: readonly ProtectedDatabase[]
}) {
  const { navigation } = useAppServices()
  const users = databasesIn(databases, storageId)
  if (!users.length) return 'No database'
  return (
    <>
      {users.slice(0, shown).map((item, index) => (
        <span key={item.id}>
          {index > 0 && ', '}
          <a href={navigation.href('backups', item.id)}>{item.name}</a>
        </span>
      ))}
      {users.length > shown && ` and ${users.length - shown} more`}
    </>
  )
}
