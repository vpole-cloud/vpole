// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { EmptyState } from '../../ui/components'
import { setupHref } from './pages'
import { backupPermissions } from './permissions'
import type { ProtectedDatabase } from './protection'

/** A database that nothing protects, with the way to change that for a reader who may. */
export function NoBackups({ database }: { database: ProtectedDatabase }) {
  const { tenant, navigation } = useAppServices()
  const { id, name, cluster, resourceGroupId } = database
  return (
    <EmptyState title={`${name} has no backups`}>
      <p>If the database or its data is lost, nothing can bring it back.</p>
      {tenant.can(backupPermissions.write, { resourceGroupId }) &&
        cluster?.lifecycle === 'Active' && (
          <a className="button button--primary" href={setupHref(navigation, id)}>
            Set up backups
          </a>
        )}
    </EmptyState>
  )
}

/** Why the backups of a database cannot be changed here: the first reason that applies. */
export function MissingConfiguration({ database }: { database: ProtectedDatabase }) {
  const { tenant } = useAppServices()
  const { policy, state, cluster, name } = database
  if (tenant.accessUnknown) return <EmptyState title="Checking your access…" />
  if (!policy) {
    if (state === 'unknown')
      return <EmptyState title="Your access does not show the backups of this database." />
    if (cluster === null)
      return <EmptyState title="This database was deleted, so its backups have no configuration." />
    if (state === 'unprotected' || state === 'deleted') return <NoBackups database={database} />
    return (
      <EmptyState title={`The backups of ${name} are stopped.`}>
        <p>vPole makes no new copies. The copies that exist can still be restored.</p>
      </EmptyState>
    )
  }
  if (policy.deleting)
    return <EmptyState title="vPole is stopping these backups, so they can no longer be changed." />
  if (policy.gitOps)
    return (
      <EmptyState title="The configuration of these backups is read-only here.">
        <p>Git manages it, so change it in the Git source.</p>
      </EmptyState>
    )
  return <EmptyState title="Your access does not let you change these backups." />
}
