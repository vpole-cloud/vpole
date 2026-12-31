// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchResourceGroupResources } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { groupContentInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { readListQuery } from '../../data/listQuery'
import { StatusBadge } from '../../ui/components'
import { Pagination } from '../../ui/InventoryControls'
import { listState } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { ConnectionCoverage } from './GroupOverview'
import { groupResources } from './listKind'
import { runs } from './mapModel'
import { NewResourceMenu } from './NewResourceMenu'
import type { IsolationScope } from './types'
import type { GroupContents } from './useGroupContents'
import { erasing, useResourceStates } from './useResourceStates'

/** Every resource of the group, page by page. */
export function GroupResources({
  groupId,
  contents,
  scopes,
}: {
  groupId: string
  contents: GroupContents
  scopes: readonly IsolationScope[]
}) {
  const { api, navigation, resourceTypes } = useAppServices()
  const origin = useApiScope(api)
  const route = readListQuery(navigation.search, 20)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'resources', groupId, route.pageNumber, route.pageSize],
    keepPrevious: true,
    interval: 60000,
    realtime: groupContentInterests(api.tenantId, groupId),
    resourceGroupId: groupId,
    load: (signal) =>
      fetchResourceGroupResources(
        api.baseUrl,
        groupId,
        route.pageNumber,
        route.pageSize,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const items = query.resource?.items ?? []
  const states = useResourceStates({
    groupId,
    // The page of the rows shown, which can still be the one before.
    view: `resources:${query.resource?.pageNumber}:${query.resource?.pageSize}`,
    resources: items,
    refreshResources: query.refresh,
  })
  const page = (pageNumber: number, pageSize = route.pageSize) => {
    const params = new URLSearchParams(navigation.search)
    params.set('page', String(pageNumber))
    params.set('pageSize', String(pageSize))
    navigation.setSearch(params)
  }
  const links = (key: string) => {
    const uses = contents.links.filter((link) => link.from === key).length
    const usedBy = contents.links.filter((link) => link.to === key).length
    return (
      [uses && `Uses ${uses}`, usedBy && `Used by ${usedBy}`].filter(Boolean).join(' · ') || '—'
    )
  }
  return (
    <>
      <ResourceList
        kind={groupResources(groupId)}
        state={listState(query, items.length, {
          laterPage: route.pageNumber > 1,
          total: query.resource?.totalCount,
        })}
        read={query}
        items={items}
        create={{ menu: <NewResourceMenu groupId={groupId} /> }}
        onFirstPage={() => page(1)}
        table={{
          label: 'Resources of this group',
          itemKey: (item) => item.registrationId,
          rowTestId: (item) => `resource-row-${item.resourceId}`,
          columns: [
            {
              id: 'name',
              label: 'Resource',
              render: (item) =>
                resourceTypes.some((type) => type.id === item.resourceTypeId) ? (
                  <a
                    href={navigation.resourceHref({
                      resourceTypeId: item.resourceTypeId,
                      resourceId: item.resourceId,
                    })}
                  >
                    {item.displayName}
                  </a>
                ) : (
                  item.displayName
                ),
            },
            {
              id: 'type',
              label: 'Type',
              render: (item) =>
                resourceTypes.find((type) => type.id === item.resourceTypeId)?.label ??
                item.resourceTypeId,
            },
            {
              id: 'status',
              label: 'Status',
              render: (item) => {
                if (!runs(item.resourceTypeId)) return '—'
                const status = states.statusOf(item)
                return status ? (
                  <StatusBadge tone={status.tone}>
                    {status === erasing ? 'Being erased' : status.label}
                  </StatusBadge>
                ) : (
                  'Not known'
                )
              },
            },
            {
              id: 'connections',
              label: 'Connections',
              render: (item) =>
                contents.connections.resource
                  ? links(`${item.resourceTypeId}:${item.resourceId}`)
                  : 'Not known',
            },
            // With one scope the column would repeat "default" in every row.
            ...(scopes.length > 1
              ? [
                  {
                    id: 'isolation',
                    label: 'Isolation scope',
                    render: (item: (typeof items)[number]) =>
                      scopes.find((scope) => scope.id === item.deployment?.isolationScopeId)
                        ?.name ?? '—',
                  },
                ]
              : []),
          ],
        }}
      />
      <ConnectionCoverage contents={contents} />
      {(query.resource?.totalCount ?? 0) > 0 && (
        <Pagination
          label="Resources"
          page={query.resource}
          pageNumber={route.pageNumber}
          pageSize={route.pageSize}
          onPage={page}
          onPageSize={(size) => page(1, size)}
        />
      )}
    </>
  )
}
