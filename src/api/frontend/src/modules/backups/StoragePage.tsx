// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { catalogId } from '../../shell/workspaceState'
import { Button, EmptyState, Notice } from '../../ui/components'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { PageHeader, ResourceNotFound } from '../../ui/ResourcePage'
import { secretType } from '../secrets/pages'
import { BackupConfirmation } from './BackupConfirmation'
import { stillHolds } from './confirmations'
import { storageType } from './pages'
import { backupPermissions } from './permissions'
import { databasesIn } from './protection'
import { StorageUsers } from './StorageUsers'
import type { BackupDestination } from './types'
import { useBackupWrites } from './useBackupWrites'
import { useBackupClient, useDestinations, useProtection } from './useProtection'

export function StoragePage({ id }: { id: string }) {
  const { tenant, navigation } = useAppServices()
  const destinations = useDestinations()
  const { databases, read } = useProtection()
  const { client } = useBackupClient()
  const [disconnecting, setDisconnecting] = useState<BackupDestination>()
  const parent = { label: 'Backup storage', href: navigation.href('backup-storage') }
  const storage = destinations.resource?.find((item) => item.id === id)
  const writes = useBackupWrites(storage?.resourceGroupId)
  if (!storage && destinations.resource && destinations.isCurrent && !destinations.isUnconfirmed)
    return <ResourceNotFound kind="storage" parent={parent} />
  if (!storage)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Backup storage" />
        <EmptyState
          title={destinations.failure ? 'Unable to open this storage.' : 'Loading storage…'}
          error={Boolean(destinations.failure)}
        >
          {destinations.failure && (
            <Button onClick={() => void destinations.refresh()}>Try again</Button>
          )}
        </EmptyState>
      </div>
    )
  const users = databases && databasesIn(databases, id)
  const mayDelete = tenant.can(backupPermissions.delete, {
    resourceGroupId: storage.resourceGroupId,
  })
  if (disconnecting && !mayDelete) setDisconnecting(undefined)
  const canDisconnect = canEditDesiredConfiguration(mayDelete, storage.gitOps)
  return (
    <div className="page">
      <PageHeader
        parent={parent}
        title={storage.name}
        actions={
          canDisconnect && <Button onClick={() => setDisconnecting(storage)}>Disconnect</Button>
        }
      >
        S3 storage for backups
      </PageHeader>
      <GitOwnershipNotice status={storage.gitOps} />
      {destinations.failure && (
        <Notice tone="error">
          {destinations.failure} The last known data is shown.{' '}
          <Button onClick={() => void destinations.refresh()}>Try again</Button>
        </Notice>
      )}
      <div className="page-columns">
        <section className="panel" aria-label="Keeps copies of">
          <h2 className="panel__title">Keeps copies of</h2>
          {databases ? (
            <p>
              <StorageUsers storageId={id} databases={databases} />
            </p>
          ) : read.failure ? (
            <Notice tone="error">
              The databases that keep copies here could not be loaded.{' '}
              <Button onClick={() => void read.refresh()}>Try again</Button>
            </Notice>
          ) : (
            <p>Loading…</p>
          )}
          <p className="field__hint">
            Copies also stay here after a database is deleted or its backups move to another
            storage.
          </p>
        </section>
        <section className="panel" aria-label="Connection">
          <h2 className="panel__title">Connection</h2>
          <dl className="create-summary">
            {[
              ['Endpoint', storage.endpoint],
              ['Bucket', storage.bucket],
              ['Folder', storage.prefix || 'The root of the bucket'],
            ].map(([name, value]) => (
              <div key={name}>
                <dt>{name}</dt>
                <dd>{value}</dd>
              </div>
            ))}
            <div>
              <dt>Credentials</dt>
              <dd>
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: secretType,
                    resourceId: storage.credentialSecretId,
                  })}
                >
                  Open the secret
                </a>
                , keys <code>{storage.accessKeyIdKey}</code> and{' '}
                <code>{storage.secretAccessKeyKey}</code>
              </dd>
            </div>
          </dl>
        </section>
      </div>
      {disconnecting && (
        <BackupConfirmation
          title={`Disconnect ${storage.name}?`}
          confirmLabel="Disconnect storage"
          writes={writes}
          unchanged={stillHolds(
            destinations,
            (item) =>
              item.id === disconnecting.id &&
              item.revision === disconnecting.revision &&
              !item.gitOps,
          )}
          refused={Boolean(users?.length)}
          onCancel={() => setDisconnecting(undefined)}
          onConfirm={() =>
            writes.run((signal) => client.deleteDestination(disconnecting, signal), {
              message: `${disconnecting.name} was disconnected.`,
              accepted: () => {
                setDisconnecting(undefined)
                navigation.openResource(
                  { resourceTypeId: storageType, resourceId: catalogId },
                  { replace: true },
                )
              },
            })
          }
        >
          {users?.length ? (
            <Notice tone="error">
              It still keeps copies of {users.map((item) => item.name).join(', ')}. Stop these
              backups and remove their copies from vPole first.
            </Notice>
          ) : (
            <p>
              vPole forgets this storage and stops using its secret. The bucket, its files and the
              secret stay.
            </p>
          )}
        </BackupConfirmation>
      )}
    </div>
  )
}
