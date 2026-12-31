// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState } from 'react'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice, StatusBadge } from '../../ui/components'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { BackupChangeForm } from './BackupForm'
import { BackupConfirmation } from './BackupConfirmation'
import { stillHolds } from './confirmations'
import { DatabaseHistory } from './DatabaseHistory'
import { DatabaseOverview } from './DatabaseOverview'
import { MissingConfiguration } from './MissingConfiguration'
import { databaseSections, policyType, setupHref } from './pages'
import { backupPermissions } from './permissions'
import { protectionWords, type ProtectedDatabase } from './protection'
import { ProtectionNotices } from './ProtectionNotices'
import { RestoreForm } from './RestoreForm'
import type { BackupPolicy } from './types'
import { useBackupWrites } from './useBackupWrites'
import { useBackupClient, usePolicyWrites, useProtection, type Protection } from './useProtection'

const parentOf = (href: string) => ({ label: 'Backups', href })

/** The backups of one database. The database itself may be gone: its copies are found here too. */
export function DatabaseBackupsPage({ id, section }: { id: string; section: string }) {
  const { navigation } = useAppServices()
  const protection = useProtection()
  const { databases, read, clusters } = protection
  const parent = parentOf(navigation.href('backups'))
  // Links from other pages know the policy and not its database.
  const database = databases?.find((item) => item.id === id || item.policy?.id === id)
  const databaseId = database?.id ?? id
  const { openResource } = navigation
  useEffect(() => {
    if (databaseId === id) return
    // The policy can be stopped here, and the address has to outlive it.
    openResource(
      {
        resourceTypeId: policyType,
        resourceId: databaseId,
        section: section === databaseSections[0].id ? undefined : section,
      },
      { replace: true },
    )
  }, [databaseId, id, openResource, section])
  if (database)
    return (
      <DatabaseBackups
        key={database.id}
        database={database}
        protection={protection}
        section={section}
      />
    )
  const failure = read.failure || clusters.failure
  if (databases && read.isCurrent && !read.isUnconfirmed && !failure)
    return <ResourceNotFound kind="database" parent={parent} />
  return (
    <div className="page">
      <PageHeader parent={parent} title="Backups of a database" />
      <EmptyState
        title={failure ? 'Unable to open these backups.' : 'Loading backups…'}
        error={Boolean(failure)}
      >
        {failure && (
          <>
            <p>{failure}</p>
            <Button onClick={() => void read.refresh()}>Try again</Button>
          </>
        )}
      </EmptyState>
    </div>
  )
}

function DatabaseBackups({
  database,
  protection: { read, policies, archives, operations },
  section,
}: {
  database: ProtectedDatabase
  protection: Protection
  section: string
}) {
  const { tenant, navigation } = useAppServices()
  const { client } = useBackupClient()
  const { change: changePolicy } = usePolicyWrites()
  const { policy, cluster, state, name, resourceGroupId } = database
  const inGroup = { resourceGroupId }
  const writes = useBackupWrites(resourceGroupId)
  // The same key goes with every attempt of one copy, so a retry cannot start a second one.
  const copyKey = useRef<{ policyId: string; key: string }>(undefined)
  const [stopping, setStopping] = useState<BackupPolicy>()
  const [visited, setVisited] = useState<readonly string[]>([section])
  const [configurationDirty, setConfigurationDirty] = useState(false)
  const [restoreDirty, setRestoreDirty] = useState(false)
  if (!visited.includes(section)) setVisited([...visited, section])

  const changeable = Boolean(policy && !policy.deleting)
  const canWrite = tenant.can(backupPermissions.write, inGroup)
  const canDelete = tenant.can(backupPermissions.delete, inGroup)
  const canRestore = tenant.can(backupPermissions.restore, inGroup)
  const canChange = canEditDesiredConfiguration(canWrite && changeable, policy?.gitOps)
  const canStop = canEditDesiredConfiguration(canDelete && changeable, policy?.gitOps)
  if (stopping && !canDelete) setStopping(undefined)
  const restorable = canRestore && Boolean(database.current || database.retired.length)
  const ready = hasHealthyCurrentQueryData(policies) && !writes.busy

  const backUpNow = () => {
    if (!policy) return
    if (copyKey.current?.policyId !== policy.id)
      copyKey.current = { policyId: policy.id, key: crypto.randomUUID() }
    const { key } = copyKey.current
    writes.run((signal) => client.run(policy.id, key, signal), {
      message: `vPole starts a copy of ${name}.`,
      accepted: () => {
        copyKey.current = undefined
      },
    })
  }
  const togglePause = () => {
    if (!policy) return
    writes.run(
      (signal) => changePolicy(policy, { ...policy, suspended: !policy.suspended }, signal),
      { message: `The schedule of ${name} is ${policy.suspended ? 'running again' : 'paused'}.` },
    )
  }
  const actions = [
    ...(canChange
      ? [
          {
            id: 'pause',
            label: policy?.suspended ? 'Resume schedule' : 'Pause schedule',
            onSelect: togglePause,
          },
        ]
      : []),
    ...(canStop
      ? [
          {
            id: 'stop',
            label: 'Stop backups',
            danger: true,
            onSelect: () => {
              writes.clearError()
              setStopping(policy)
            },
          },
        ]
      : []),
  ]
  const word = protectionWords[state]
  return (
    <ResourcePage
      id={database.id}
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
          {state === 'stopped' && canWrite && cluster?.lifecycle === 'Active' && (
            <a className="button button--primary" href={setupHref(navigation, database.id)}>
              Set up backups
            </a>
          )}
          {canWrite && changeable && state !== 'deleted' && (
            <Button disabled={!ready} onClick={backUpNow}>
              Back up now
            </Button>
          )}
          {actions.length > 0 && (
            <Menu
              label="More actions"
              className="ui-menu--actions"
              trigger={
                <>
                  More actions <ChevronIcon />
                </>
              }
              disabled={!ready}
              groups={[{ items: actions }]}
            />
          )}
        </>
      }
      notices={
        <>
          {read.failure && (
            <Notice tone="error">
              {read.failure} The last known state is shown.{' '}
              <Button onClick={() => void read.refresh()}>Try again</Button>
            </Notice>
          )}
          {operations.failure && (
            <Notice tone="error">
              The history could not be {operations.resource ? 'refreshed' : 'loaded'}, so a copy
              that failed may be missing here.{' '}
              <Button onClick={() => void operations.refresh()}>Try again</Button>
            </Notice>
          )}
          {writes.error && !stopping && <Notice tone="error">{writes.error}</Notice>}
          <ProtectionNotices database={database} />
        </>
      }
      section={section}
      sections={databaseSections
        .filter(
          (item) =>
            (item.id !== 'restore' || restorable) &&
            (item.id !== 'configuration' || Boolean(policy) || configurationDirty),
        )
        .map((item) => ({
          ...item,
          dirty:
            (item.id === 'configuration' && configurationDirty) ||
            (item.id === 'restore' && restoreDirty),
        }))}
    >
      {section === 'overview' && <DatabaseOverview database={database} archives={archives} />}
      {/* The two forms stay mounted, so a draft survives a look at another section. */}
      {visited.includes('restore') && (
        <div hidden={section !== 'restore'}>
          {restorable ? (
            <RestoreForm
              database={database}
              archives={archives}
              active={section === 'restore'}

              onDirtyChange={setRestoreDirty}
            />
          ) : (
            <EmptyState
              title={
                canRestore
                  ? 'There are no copies to restore from.'
                  : 'Your access does not let you restore this database.'
              }
            />
          )}
        </div>
      )}
      {visited.includes('configuration') && (
        <div hidden={section !== 'configuration'}>
          {canChange || (canWrite && configurationDirty) ? (
            <BackupChangeForm
              database={database}
              locked={!canChange}
              onDirtyChange={setConfigurationDirty}
            />
          ) : (
            <MissingConfiguration database={database} />
          )}
        </div>
      )}
      {section === 'history' && <DatabaseHistory database={database} />}
      {stopping && (
        <BackupConfirmation
          title={`Stop backups of ${name}?`}
          confirmLabel="Stop backups"
          writes={writes}
          unchanged={stillHolds(
            policies,
            (item) =>
              item.id === stopping.id &&
              item.revision === stopping.revision &&
              !item.deleting &&
              !item.gitOps,
          )}
          onCancel={() => setStopping(undefined)}
          onConfirm={() =>
            writes.run((signal) => client.deletePolicy(stopping, signal), {
              message: `vPole is stopping the backups of ${name}.`,
              accepted: () => setStopping(undefined),
            })
          }
        >
          <p>
            vPole makes no new copies of {name}, and the changes made from now on cannot be
            restored. The copies that exist stay in the storage and can still be restored.
          </p>
        </BackupConfirmation>
      )}
    </ResourcePage>
  )
}
