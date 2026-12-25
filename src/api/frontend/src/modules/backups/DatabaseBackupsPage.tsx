// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, EmptyState, StatusBadge } from '../../ui/components'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { DatabaseHistory } from './DatabaseHistory'
import { DatabaseOverview } from './DatabaseOverview'
import { databaseSections } from './pages'
import { backupPermissions } from './permissions'
import { BackupForm } from './BackupForm'
import { protectionWords, type ProtectedDatabase } from './protection'
import { ProtectionNotices } from './ProtectionNotices'
import { RestoreForm } from './RestoreForm'
import { useProtection } from './useProtection'

const parentOf = (href: string) => ({ label: 'Backups', href })

/** The backups of one database. The database itself may be gone: its copies are found here too. */
export function DatabaseBackupsPage({ id, section }: { id: string; section: string }) {
  const { navigation } = useAppServices()
  const { databases, read } = useProtection()
  const parent = parentOf(navigation.href('backups'))
  // Links from other pages know the policy and not its database.
  const database = databases?.find((item) => item.id === id || item.policy?.id === id)
  if (database)
    return <DatabaseBackups key={database.id} database={database} section={section} pageId={id} />
  if (databases && read.isCurrent)
    return <ResourceNotFound kind="database" parent={parent} deleted={false} />
  return (
    <div className="page">
      <PageHeader parent={parent} title="Backups of a database" />
      <EmptyState
        title={read.failure ? 'Unable to open these backups.' : 'Loading backups…'}
        error={Boolean(read.failure)}
      >
        {read.failure && (
          <>
            <p>{read.failure}</p>
            <Button onClick={() => void read.refresh()}>Try again</Button>
          </>
        )}
      </EmptyState>
    </div>
  )
}

function DatabaseBackups({
  database,
  section,
  pageId,
}: {
  database: ProtectedDatabase
  section: string
  pageId: string
}) {
  const { tenant, navigation } = useAppServices()
  const { policy, cluster, state, name, resourceGroupId } = database
  const [stopping, setStopping] = useState(false)
  const inGroup = { resourceGroupId }
  const changeable = Boolean(policy && !policy.deleting)
  const canWrite = tenant.can(backupPermissions.write, inGroup)
  const canChange = canEditDesiredConfiguration(canWrite && changeable, policy?.gitOps)
  const canStop = canEditDesiredConfiguration(
    tenant.can(backupPermissions.delete, inGroup) && changeable,
    policy?.gitOps,
  )
  const canRestore = tenant.can(backupPermissions.restore, inGroup)
  const hasCopies = Boolean(database.current) || database.retired.length > 0
  const restorable = canRestore && hasCopies
  const actions = [
    ...(canChange
      ? [{ id: 'pause', label: policy?.suspended ? 'Resume schedule' : 'Pause schedule' }]
      : []),
    ...(canStop ? [{ id: 'stop', label: 'Stop backups', danger: true }] : []),
  ]
  const word = protectionWords[state]
  return (
    <ResourcePage
      id={pageId}
      parent={parentOf(navigation.href('backups'))}
      title={name}
      description={
        cluster ? (
          <>
            Backups of the PostgreSQL database{' '}
            <a
              href={navigation.resourceHref({
                resourceTypeId: database.resourceType,
                resourceId: database.id,
              })}
            >
              {name}
            </a>
          </>
        ) : cluster === null ? (
          'Copies of a PostgreSQL database that was deleted'
        ) : (
          'Backups of a PostgreSQL database'
        )
      }
      status={<StatusBadge tone={word.tone}>{word.label}</StatusBadge>}
      actions={
        <>
          {canWrite && changeable && <Button>Back up now</Button>}
          {actions.length > 0 && (
            <Menu
              label="More actions"
              className="ui-menu--actions"
              trigger={
                <>
                  More actions <ChevronIcon />
                </>
              }
              groups={[
                {
                  items: actions.map((action) => ({
                    ...action,
                    onSelect: () => action.id === 'stop' && setStopping(true),
                  })),
                },
              ]}
            />
          )}
        </>
      }
      notices={<ProtectionNotices database={database} />}
      section={section}
      sections={databaseSections.filter(
        (item) =>
          (item.id !== 'restore' || restorable) && (item.id !== 'configuration' || Boolean(policy)),
      )}
    >
      {section === 'overview' && <DatabaseOverview database={database} pageId={pageId} />}
      {section === 'restore' &&
        (restorable ? (
          <RestoreForm database={database} />
        ) : (
          <EmptyState
            title={
              canRestore
                ? 'There are no copies to restore from.'
                : 'Your access does not let you restore this database.'
            }
          />
        ))}
      {section === 'configuration' &&
        (canChange ? (
          <BackupForm database={database} />
        ) : (
          <EmptyState title="The configuration of these backups is read-only." />
        ))}
      {section === 'history' && <DatabaseHistory database={database} />}
      {stopping && canStop && (
        <ConfirmationDialog
          title={`Stop backups of ${name}?`}
          confirmLabel="Stop backups"
          onCancel={() => setStopping(false)}
          onConfirm={() => setStopping(false)}
        >
          vPole makes no new copies of {name}, and the changes made from now on cannot be restored.
          The copies that exist stay in the storage and can still be restored.
        </ConfirmationDialog>
      )}
    </ResourcePage>
  )
}
