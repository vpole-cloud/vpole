// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchResourceGroup } from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { ResourceGroup } from '../../types'
import { Button, EmptyState, Notice } from '../../ui/components'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { ResourceActivity } from '../audit/ResourceActivity'
import { GroupTelemetry } from '../telemetry/GroupTelemetry'
import { GroupTelemetryForm } from '../telemetry/GroupTelemetryForm'
import { telemetrySection } from '../telemetry/pages'
import { DeleteGroup } from './DeleteGroup'
import { GroupConfiguration } from './GroupConfiguration'
import { GroupIsolation } from './GroupIsolation'
import { GroupOverview } from './GroupOverview'
import { GroupResources } from './GroupResources'
import { NewResourceMenu } from './NewResourceMenu'
import { groupList, groupSections, groupType } from './pages'
import { resourceGroupPermissions } from './permissions'
import { useGroupContents } from './useGroupContents'
import { useIsolationScopes } from './useIsolation'
import './groups.css'

export function GroupPage({ id, section }: { id: string; section: string }) {
  const { api, navigation } = useAppServices()
  const origin = useApiScope(api)
  const details = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'detail', id],
    interval: 60000,
    realtime: groupInterests(api.tenantId, id),
    resourceGroupId: id,
    load: (signal) =>
      fetchResourceGroup(api.baseUrl, id, origin.credential(), api.tenantId, signal),
  })
  const group = details.resource
  const parent = { label: groupList, href: navigation.href('resource-groups') }
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  if (details.errorStatus === 404 || (!group && details.errorStatus === 400))
    return <ResourceNotFound kind="resource group" parent={parent} />
  if (!group)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Resource group" />
        <EmptyState
          title={details.status === 'error' ? 'Unable to open this group.' : 'Loading group…'}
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
    <LoadedGroup
      group={group}
      section={section}
      parent={parent}
      error={details.error}
      onRefresh={details.refresh}
    />
  )
}

function LoadedGroup({
  group,
  section,
  parent,
  error,
  onRefresh,
}: {
  group: ResourceGroup
  section: string
  parent: { label: string; href: string }
  error: string
  onRefresh: () => Promise<unknown>
}) {
  const { tenant, navigation } = useAppServices()
  const { id } = group
  const canWrite = canEditDesiredConfiguration(
    tenant.can(resourceGroupPermissions.write, { resourceGroupId: id }),
    group.gitOps,
  )
  const canDelete = canEditDesiredConfiguration(
    tenant.can(resourceGroupPermissions.delete),
    group.gitOps,
  )
  const contents = useGroupContents(id, section)
  const scopes = useIsolationScopes(id, ['resources', 'isolation'].includes(section))
  const [deleting, setDeleting] = useState(false)
  const [visited, setVisited] = useState(section === 'configuration')
  const [dirty, setDirty] = useState(false)
  const [scopeDirty, setScopeDirty] = useState(false)
  const [telemetryDirty, setTelemetryDirty] = useState(false)
  if (section === 'configuration' && !visited) setVisited(true)
  // The message of an empty group offers the same action.
  const empty =
    section === 'overview'
      ? contents.resources.resource?.totalCount === 0
      : section === 'resources' && group.resourceCount === 0
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={group.name}
      description={group.description}
      status={null}
      actions={
        <>
          {!empty && <NewResourceMenu groupId={id} />}
          {canDelete && (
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
                      label: 'Delete group',
                      danger: true,
                      onSelect: () => setDeleting(true),
                    },
                  ],
                },
              ]}
            />
          )}
        </>
      }
      notices={
        <>
          <GitOwnershipNotice status={group.gitOps} />
          {error && (
            <Notice tone="error">
              {error} The last loaded data is shown.{' '}
              <Button onClick={() => void onRefresh()}>Try again</Button>
            </Notice>
          )}
        </>
      }
      section={section === telemetrySection ? 'configuration' : section}
      sections={groupSections.map((item) => ({
        ...item,
        dirty:
          (item.id === 'configuration' && (dirty || telemetryDirty)) ||
          (item.id === 'isolation' && scopeDirty),
      }))}
    >
      {section === 'overview' && (
        <GroupOverview
          groupId={id}
          contents={contents}
          resourcesHref={navigation.href('resource-groups', id, 'resources')}
        />
      )}
      {section === 'resources' && (
        <GroupResources groupId={id} contents={contents} scopes={scopes.resource ?? []} />
      )}
      {/* A typed name of a new scope survives a look at another section. */}
      {(section === 'isolation' || scopeDirty) && (
        <div hidden={section !== 'isolation'}>
          <GroupIsolation groupId={id} scopes={scopes} onDirtyChange={setScopeDirty} />
        </div>
      )}
      {/* Stays mounted, so a draft survives a look at another section. */}
      {visited && (
        <div hidden={section !== 'configuration'}>
          {canWrite ? (
            <GroupConfiguration group={group} onDirtyChange={setDirty} />
          ) : (
            <EmptyState
              title={
                group.gitOps
                  ? 'Edit this configuration in Git.'
                  : 'Your access does not allow changing this.'
              }
            />
          )}
        </div>
      )}
      {section === 'configuration' && <GroupTelemetry resourceGroupId={id} />}
      <GroupTelemetryForm
        group={group}
        shown={section === telemetrySection}
        onDirtyChange={setTelemetryDirty}
      />
      {section === 'activity' && (
        <ResourceActivity resourceType={groupType} resourceId={id} resourceGroupId={id} />
      )}
      {deleting && canDelete && <DeleteGroup group={group} onCancel={() => setDeleting(false)} />}
    </ResourcePage>
  )
}
