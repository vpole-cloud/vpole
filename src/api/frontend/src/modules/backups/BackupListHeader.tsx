// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { PageHeader } from '../../ui/ResourcePage'
import { backupLists } from './pages'

/** The heading of the three lists of Backups and the links between them. */
export function BackupListHeader({
  actions,
  children,
}: {
  actions?: ReactNode
  children: ReactNode
}) {
  const { navigation } = useAppServices()
  const current = backupLists.find(({ viewId }) => viewId === navigation.viewId)!
  return (
    <>
      <PageHeader title={current.title} actions={actions}>
        {children}
      </PageHeader>
      <nav className="section-links" aria-label="Backups">
        {backupLists.map(({ viewId, label }) => (
          <a
            key={viewId}
            href={navigation.href(viewId)}
            aria-current={viewId === navigation.viewId ? 'page' : undefined}
          >
            {label}
          </a>
        ))}
      </nav>
    </>
  )
}
