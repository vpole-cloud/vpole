// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice } from '../../ui/components'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { ResourceActivity } from '../audit/ResourceActivity'
import { secretPermissions } from '../secrets/permissions'
import { DeliveryBadge } from './DeliveryState'
import { DestinationConfiguration } from './DestinationConfiguration'
import { DestinationDeletionDialog } from './DestinationDeletionDialog'
import { DestinationOverview } from './DestinationOverview'
import { destinationSections, telemetryList, telemetryType } from './pages'
import { telemetryPermissions } from './permissions'
import type { TelemetryDestination } from './types'
import { useDestination, useTelemetryClient } from './useDestinations'
import { useSecretChoices } from './useSecretChoices'
import { useTelemetryWrites } from './useTelemetryWrites'

export function DestinationPage({ id, section }: { id: string; section: string }) {
  const { navigation } = useAppServices()
  const read = useDestination(id)
  const destination = read.resource
  const parent = { label: telemetryList, href: navigation.href(navigation.viewId) }
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  if (read.errorStatus === 404 || (!destination && read.errorStatus === 400))
    return <ResourceNotFound kind="destination" parent={parent} />
  if (!destination)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Destination" />
        <EmptyState
          title={read.failure ? 'Unable to open this destination.' : 'Loading destination…'}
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
  return (
    <Destination
      destination={destination}
      section={section}
      parent={parent}
      failure={read.failure}
      onRefresh={read.refresh}
    />
  )
}

function Destination({
  destination,
  section,
  parent,
  failure,
  onRefresh,
}: {
  destination: TelemetryDestination
  section: string
  parent: { label: string; href: string }
  /** Why the last read failed. */
  failure: string
  onRefresh: () => Promise<unknown>
}) {
  const { api, tenant, navigation } = useAppServices()
  const { id, name, resourceGroupId, isolationScopeId, settings, delivery, gitOps } = destination
  const { client } = useTelemetryClient()
  const restore = useTelemetryWrites(resourceGroupId)
  const secrets = useSecretChoices(resourceGroupId, isolationScopeId)
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: Boolean(api.tenantId),
  })
  const groupName = (groupId: string) => groups.items.find((group) => group.id === groupId)?.name
  const [deleting, setDeleting] = useState(false)
  const [visited, setVisited] = useState(section === 'configuration')
  const [dirty, setDirty] = useState(false)
  if (section === 'configuration' && !visited) setVisited(true)

  const inGroup = { resourceGroupId }
  const mayWrite = tenant.can(telemetryPermissions.write, inGroup)
  const mayUseSecrets = tenant.can(secretPermissions.write, inGroup)
  const usesSecrets = settings.headers.length > 0 || settings.tls.mode === 'CustomCa'
  // Any change sends the values of the secrets somewhere, so the server asks for access to them too.
  const canConfigure = canEditDesiredConfiguration(
    mayWrite && (mayUseSecrets || !usesSecrets),
    gitOps,
  )
  const canDelete = canEditDesiredConfiguration(
    tenant.can(telemetryPermissions.delete, inGroup),
    gitOps,
  )
  if (deleting && !canDelete) setDeleting(false)
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={name}
      description={
        <>
          In{' '}
          <a
            href={navigation.resourceHref({
              resourceTypeId: 'pole/resource-group',
              resourceId: resourceGroupId,
            })}
          >
            {groupName(resourceGroupId) ?? resourceGroupId}
          </a>
        </>
      }
      status={delivery && <DeliveryBadge delivery={delivery} />}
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
                    label: 'Delete destination',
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
          {failure && (
            <Notice tone="error">
              {failure} The last known data is shown.{' '}
              <Button onClick={() => void onRefresh()}>Try again</Button>
            </Notice>
          )}
          {restore.error instanceof Error && (
            <Notice tone="error">The access could not be restored. {restore.error.message}</Notice>
          )}
        </>
      }
      section={section}
      sections={destinationSections.map((item) => ({
        ...item,
        dirty: item.id === 'configuration' && dirty,
      }))}
    >
      {section === 'overview' && (
        <DestinationOverview
          destination={destination}
          groupName={groupName}
          secrets={secrets}
          editHref={
            canConfigure ? navigation.href(navigation.viewId, id, 'configuration') : undefined
          }
          restoring={restore.busy}
          onRestore={() =>
            restore.run((signal) => client.update(destination, settings, signal), {
              message: `${name} can read its secrets again.`,
            })
          }
        />
      )}
      {/* Stays mounted, so a draft survives a look at another section. */}
      {visited && (
        <div hidden={section !== 'configuration'}>
          <DestinationConfiguration
            destination={destination}
            shown={section === 'configuration'}
            secrets={secrets}
            mayWrite={mayWrite}
            mayUseSecrets={mayUseSecrets}
            canConfigure={canConfigure}
            onDirtyChange={setDirty}
          />
        </div>
      )}
      {section === 'activity' && (
        <ResourceActivity
          resourceType={telemetryType}
          resourceId={id}
          resourceGroupId={resourceGroupId}
        />
      )}
      {deleting && canDelete && (
        <DestinationDeletionDialog
          destination={destination}
          groupName={groupName}
          secrets={secrets}
          onClose={() => setDeleting(false)}
        />
      )}
    </ResourcePage>
  )
}
