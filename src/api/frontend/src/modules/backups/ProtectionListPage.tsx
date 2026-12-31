// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { Button, Notice, StatusBadge } from '../../ui/components'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { RelativeTime } from '../../ui/RelativeTime'
import { ResourceList } from '../../ui/ResourceList'
import { BackupListHeader } from './BackupListHeader'
import { setupHref } from './pages'
import { postgresPermissions } from '../postgres/permissions'
import { backupPermissions } from './permissions'
import { protectionWords, type ProtectedDatabase } from './protection'
import { formatMoment } from './texts'
import { useDestinations, useProtection } from './useProtection'

const databases = {
  one: 'database',
  many: 'databases',
  purpose: 'A backup keeps copies of a database in an S3 storage, so you can get its data back.',
  read: backupPermissions.read,
  create: {
    label: 'Set up backups',
    verb: 'set up',
    permission: backupPermissions.write,
    context: inAnyGroup,
  },
} satisfies ListKind
/** The list is empty only without a database, so that is what a user creates first. */
const noDatabases = {
  ...databases,
  next: 'Create a PostgreSQL database first, then set up its backups here.',
  create: { label: 'New database', permission: postgresPermissions.write, context: inAnyGroup },
} satisfies ListKind

/** Every database, those that need attention first: is it backed up, and how old is the last copy? */
export function ProtectionListPage() {
  const { api, tenant, navigation } = useAppServices()
  const protection = useProtection()
  const destinations = useDestinations()
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const state = listState(protection.read, protection.databases?.length ?? 0)
  const createHref = navigation.href('backups', 'create')
  const storageOf = (database: ProtectedDatabase) => {
    const id = database.policy?.destinationId ?? database.retired[0]?.destinationId
    const storage = destinations.resource?.find((item) => item.id === id)
    return storage ? (
      <a href={navigation.href('backup-storage', storage.id)}>{storage.name}</a>
    ) : (
      '—'
    )
  }
  return (
    <div className="page">
      <BackupListHeader
        actions={
          showsListTools(state, protection.read) &&
          mayCreate(tenant, databases) && (
            <a className="button button--primary" href={createHref}>
              {databases.create.label}
            </a>
          )
        }
      >
        Which databases you can get back, and from when.
      </BackupListHeader>
      {state === 'rows' && protection.operations.failure && (
        <Notice tone="error">
          The history could not be {protection.operations.resource ? 'refreshed' : 'loaded'}, so a
          copy that failed may be missing here.{' '}
          <Button onClick={() => void protection.operations.refresh()}>Try again</Button>
        </Notice>
      )}
      {state === 'rows' && protection.clusters.failure && (
        <Notice tone="error">
          The databases could not be {protection.clusters.resource ? 'refreshed' : 'loaded'}, so
          those without backups may be missing here.{' '}
          <Button onClick={() => void protection.clusters.refresh()}>Try again</Button>
        </Notice>
      )}
      <ResourceList
        kind={state === 'nothing' ? noDatabases : databases}
        state={state}
        read={protection.read}
        create={{ href: navigation.href('postgres', 'create') }}
        items={protection.databases ?? []}
        table={{
          label: 'Backups of databases',
          itemKey: (item) => item.id,
          rowTestId: (item) => `backup-database-${item.id}`,
          columns: [
            {
              id: 'name',
              label: 'Database',
              render: (item) => (
                <>
                  <a href={navigation.href('backups', item.id)}>{item.name}</a>
                  {item.cluster === null && <p className="field__hint">Deleted database</p>}
                </>
              ),
            },
            {
              id: 'state',
              label: 'Backups',
              render: ({ state }) => (
                <StatusBadge tone={protectionWords[state].tone}>
                  {protectionWords[state].label}
                </StatusBadge>
              ),
            },
            { id: 'last', label: 'Last good copy', render: (item) => <LastCopy item={item} /> },
            {
              id: 'next',
              label: 'Next copy',
              render: (item) =>
                item.policy?.nextScheduledAt && item.state !== 'deleted' ? (
                  formatMoment(item.policy.nextScheduledAt)
                ) : item.state === 'unprotected' &&
                  item.cluster?.lifecycle === 'Active' &&
                  tenant.can(backupPermissions.write, { resourceGroupId: item.resourceGroupId }) ? (
                  <a href={setupHref(navigation, item.id)}>Set up backups</a>
                ) : (
                  '—'
                ),
            },
            { id: 'storage', label: 'Storage', render: storageOf },
            {
              id: 'group',
              label: 'Resource group',
              render: ({ resourceGroupId }) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: 'pole/resource-group',
                    resourceId: resourceGroupId,
                  })}
                >
                  {groups.items.find((group) => group.id === resourceGroupId)?.name ??
                    (groups.isInitialLoading ? 'Loading…' : resourceGroupId)}
                </a>
              ),
            },
          ],
        }}
      />
    </div>
  )
}

function LastCopy({ item: { policy, state } }: { item: ProtectedDatabase }) {
  if (policy)
    return policy.lastSuccessfulBackupAt ? (
      <RelativeTime at={policy.lastSuccessfulBackupAt} />
    ) : (
      'None'
    )
  return state === 'stopped' ? 'Earlier copies are kept' : '—'
}
