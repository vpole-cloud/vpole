// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchResourceGroup, fetchSecret } from '../../api'
import { useAppServices } from '../../shell/AppContext'
import type { SecretMetadata } from '../../types'
import { Button, EmptyState, Notice, StatusBadge } from '../../ui/components'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { ResourceActivity } from '../audit/ResourceActivity'
import { failureReason, secretStatus } from './delivery'
import { secretList, secretSections, secretType } from './pages'
import { secretPermissions } from './permissions'
import { useSecretQuery, useSecretScope } from './queries'
import { SecretDeletionDialog } from './SecretDeletionDialog'
import { SecretOverview } from './SecretOverview'
import { DeliveryProblems } from './SecretUser'
import { SecretUsers } from './SecretUsers'
import { SecretValues } from './SecretValues'
import type { SecretProjection } from './types'
import { useGroupResources, useSecretDeliveries } from './useSecretDeliveries'

export function SecretPage({ id, section }: { id: string; section: string }) {
  const { api, navigation } = useAppServices()
  const details = useSecretQuery(
    ['secrets', 'detail', id],
    (token, signal) => fetchSecret(api.baseUrl, id, token, api.tenantId, signal),
    { interval: 60000 },
  )
  const secret = details.resource
  const parent = { label: secretList, href: navigation.href('secrets') }
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  if (details.errorStatus === 404 || (!secret && details.errorStatus === 400))
    return <ResourceNotFound kind="secret" parent={parent} />
  if (!secret)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Secret" />
        <EmptyState
          title={details.status === 'error' ? 'Unable to open this secret.' : 'Loading secret…'}
          error={details.status === 'error'}
        >
          {details.error && <p>{details.error}</p>}
          {details.status === 'error' && (
            <Button onClick={() => void details.refresh()}>Try again</Button>
          )}
        </EmptyState>
      </div>
    )
  return (
    <LoadedSecret
      secret={secret}
      section={section}
      parent={parent}
      error={details.error}
      onRefresh={details.refresh}
    />
  )
}

function LoadedSecret({
  secret,
  section,
  parent,
  error,
  onRefresh,
}: {
  secret: SecretMetadata
  section: string
  parent: { label: string; href: string }
  /** Why the last read of the secret failed. */
  error: string
  onRefresh: () => Promise<SecretMetadata | null>
}) {
  const { api, tenant, navigation, resourceTypes } = useAppServices()
  const { id, resourceGroupId, managedBy, gitOps, missingValueKeys } = secret
  const origin = useSecretScope(resourceGroupId)
  const inGroup = { resourceGroupId }
  const active = secret.lifecycle === 'Active'
  const canWrite = active && tenant.can(secretPermissions.write, inGroup)
  const canReplace = canWrite && !managedBy
  const canDelete = active && tenant.can(secretPermissions.delete, inGroup) && !managedBy && !gitOps
  // Sharing a credential of another resource exposes it to one more workload, so it needs more.
  const canAdd =
    canWrite &&
    managedBy?.sharingPolicy !== 'OwnerOnly' &&
    (!managedBy || tenant.can(secretPermissions.managedBindingsWrite, inGroup))
  const group = useSecretQuery(
    ['resource-groups', 'detail', resourceGroupId],
    (token, signal) =>
      fetchResourceGroup(api.baseUrl, resourceGroupId, token, api.tenantId, signal),
    { resourceGroupId },
  )
  const deliveries = useSecretDeliveries(secret)
  const resources = useGroupResources(secret)
  const [deleting, setDeleting] = useState(false)
  const [valuesDirty, setValuesDirty] = useState(false)
  const [visited, setVisited] = useState(section === 'values')
  if (section === 'values' && !visited) setVisited(true)
  const changed = () => origin.invalidate([['secrets'], ['audit-records']])
  const { users } = deliveries
  const status = secretStatus(secret, users)
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={secret.name}
      description={
        <>
          Secret in{' '}
          <a
            href={navigation.resourceHref({
              resourceTypeId: 'pole/resource-group',
              resourceId: resourceGroupId,
            })}
          >
            {group.resource?.name ?? resourceGroupId}
          </a>
          {secret.purpose && ` · ${secret.purpose}`}
        </>
      }
      status={
        // Before the first answer nothing is known, which is no state of the secret.
        (users || deliveries.error || status.state) && (
          <StatusBadge data-testid="secret-status" tone={status.tone}>
            {status.label}
          </StatusBadge>
        )
      }
      actions={
        canDelete && (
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
                items: [
                  {
                    id: 'delete',
                    label: 'Delete secret',
                    danger: true,
                    onSelect: () => setDeleting(true),
                  },
                ],
              },
            ]}
          />
        )
      }
      notices={
        <>
          <GitOwnershipNotice status={gitOps} />
          {managedBy && (
            <Notice>
              <a
                href={navigation.resourceHref({
                  resourceTypeId: managedBy.resourceType,
                  resourceId: managedBy.resourceId,
                })}
              >
                {resourceTypes.find((type) => type.id === managedBy.resourceType)?.label ??
                  'Another resource'}
              </a>{' '}
              manages this secret. Change its values there.{' '}
              {managedBy.sharingPolicy === 'OwnerOnly'
                ? 'Only its owner can use it.'
                : 'Other resources can use it too.'}
            </Notice>
          )}
          {error && (
            <Notice tone="error">
              {error} The last loaded data is shown.{' '}
              <Button onClick={() => void onRefresh()}>Try again</Button>
            </Notice>
          )}
          {deliveries.error && (
            <Notice tone="error">
              {users
                ? 'The deliveries may be out of date.'
                : 'Where this secret is used could not be loaded.'}{' '}
              <Button onClick={() => void deliveries.refresh()}>Try again</Button>
            </Notice>
          )}
          {Boolean(missingValueKeys?.length) && (
            <Notice tone="error">
              Values are missing: {missingValueKeys!.join(', ')}. Resources that need them do not
              get this secret until you supply the values.{' '}
              {canReplace && section !== 'values' && (
                <a href={navigation.href('secrets', id, 'values')}>Supply values</a>
              )}
            </Notice>
          )}
          <DeliveryProblems
            secret={secret}
            users={users ?? []}
            resources={resources}
            usersHref={navigation.href('secrets', id, 'used-by')}
          />
          <Leftovers items={deliveries.leftovers} />
        </>
      }
      section={section}
      sections={secretSections.map((item) => ({
        ...item,
        dirty: item.id === 'values' && valuesDirty,
      }))}
    >
      {section === 'overview' && (
        <SecretOverview
          secret={secret}
          deliveries={deliveries}
          resources={resources}
          canReplace={canReplace}
        />
      )}
      {/* Stays mounted, so the key names survive a look at another section. The values do not. */}
      {visited && (
        <div hidden={section !== 'values'}>
          <SecretValues
            key={origin.writeIdentity}
            secret={secret}
            active={section === 'values'}
            canReplace={canReplace}
            onDirtyChange={setValuesDirty}
            onRefresh={onRefresh}
            onSaved={changed}
          />
        </div>
      )}
      {section === 'used-by' && (
        <SecretUsers
          secret={secret}
          deliveries={deliveries}
          resources={resources}
          canAdd={canAdd}
          canRemove={canWrite}
          onChanged={changed}
        />
      )}
      {section === 'activity' && (
        <ResourceActivity
          live
          resourceType={secretType}
          resourceId={id}
          resourceGroupId={resourceGroupId}
        />
      )}
      {deleting && canDelete && (
        <SecretDeletionDialog
          secret={secret}
          users={users}
          resources={resources}
          onClose={() => setDeleting(false)}
        />
      )}
    </ResourcePage>
  )
}

/** Copies that vPole still has to remove from a cluster. */
function Leftovers({ items }: { items: readonly SecretProjection[] }) {
  if (!items.length) return null
  const failed = items.find((item) => item.health === 'Failed')
  const copies = items.length === 1 ? 'a copy' : `${items.length} copies`
  return failed ? (
    <Notice tone="warning">
      {items.length === 1 ? 'A copy' : 'Copies'} of this secret could not be removed from the
      cluster. {failureReason(failed.failureCode)} vPole tries again every minute.
    </Notice>
  ) : (
    <Notice>vPole is removing {copies} that no resource uses.</Notice>
  )
}
