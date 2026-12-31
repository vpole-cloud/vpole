// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { listSeaweedFS } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { readListQuery } from '../../data/listQuery'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { lifecycleLabel } from '../../ui/deletion/retention'
import { isClosing } from './closing'
import { diskText, modeLabels, seaweedFSList } from './pages'
import { seaweedFSPermissions } from './permissions'
import { seaweedFSType } from './types'

const instances = {
  one: 'SeaweedFS instance',
  many: 'SeaweedFS instances',
  purpose: 'SeaweedFS stores files that applications read over the S3 protocol.',
  next: 'Create an instance, then a bucket for each application.',
  read: seaweedFSPermissions.read,
  create: { label: 'New SeaweedFS', permission: seaweedFSPermissions.write, context: inAnyGroup },
} satisfies ListKind

/** One page of instances. The search and the page live in the address. */
export function SeaweedFSListPage() {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { pageNumber, pageSize, search } = readListQuery(navigation.search)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['seaweedfs', 'inventory', pageNumber, pageSize, search],
    enabled: Boolean(tenant.active),
    keepPrevious: true,
    interval: 60000,
    realtime: resourceInterests('seaweedfs', api.tenantId),
    load: (signal) =>
      listSeaweedFS({ ...api, token: credential() }, pageNumber, pageSize, search, signal),
  })
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const page = query.resource
  const items = page?.items ?? []
  const now = useNow(items.some((instance) => instance.lifecycle === 'Deleting'))
  const lastPage = Math.max(1, Math.ceil((page?.totalCount ?? 0) / pageSize))
  useEffect(() => {
    if (query.status === 'success' && query.isCurrent && pageNumber > lastPage) {
      const params = new URLSearchParams(navigation.search)
      params.set('page', String(lastPage))
      navigation.setSearch(params, { replace: true })
    }
  }, [query.status, query.isCurrent, pageNumber, lastPage, navigation])
  const open = (values: { page: number; pageSize?: number; search?: string }) => {
    const params = new URLSearchParams(navigation.search)
    params.set('page', String(values.page))
    params.set('pageSize', String(values.pageSize ?? pageSize))
    const wanted = values.search ?? search
    if (wanted) params.set('search', wanted)
    else params.delete('search')
    navigation.setSearch(params)
  }
  const state = listState(query, items.length, {
    filtered: Boolean(search),
    laterPage: pageNumber > 1,
    total: page?.totalCount,
  })
  const tools = showsListTools(state, query, Boolean(search))
  const createHref = navigation.href('seaweedfs', 'create')
  return (
    <div className="page">
      <PageHeader
        title={seaweedFSList}
        actions={
          tools &&
          mayCreate(tenant, instances) && (
            <a className="button button--primary" href={createHref}>
              {instances.create.label}
            </a>
          )
        }
      >
        {/* An empty list says it in its own message. */}
        {tools && instances.purpose}
      </PageHeader>
      {tools && (
        <InventorySearch
          search={search}
          placeholder="Search SeaweedFS instances"
          onSearch={(value) => open({ page: 1, search: value })}
        />
      )}
      <ResourceList
        kind={instances}
        state={state}
        read={query}
        items={items}
        filter={search}
        onClearFilters={() => open({ page: 1, search: '' })}
        onFirstPage={() => open({ page: 1 })}
        create={{ href: createHref }}
        table={{
          label: seaweedFSList,
          itemKey: (instance) => instance.id,
          rowTestId: (instance) => `resource-row-${instance.id}`,
          columns: [
            {
              id: 'name',
              label: 'Instance',
              render: (instance) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: seaweedFSType,
                    resourceId: instance.id,
                  })}
                >
                  {instance.name}
                </a>
              ),
            },
            {
              id: 'status',
              label: 'Status',
              render: (instance) => (
                <ResourceStatus
                  stopsWhenDeleted
                  stopping={isClosing}
                  lifecycle={lifecycleLabel(instance, now)}
                  placement={instance.placement}
                />
              ),
            },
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
            {
              id: 'size',
              label: 'Mode and size',
              render: ({ spec }) => `${modeLabels[spec.mode]}, ${diskText(spec)}`,
            },
            { id: 'tags', label: 'Tags', render: (instance) => instance.tags.join(', ') || '—' },
          ],
        }}
      />
      {(state === 'rows' || pageNumber > 1) && (
        <Pagination
          label="SeaweedFS"
          page={page}
          pageNumber={pageNumber}
          pageSize={pageSize}
          onPage={(number) => open({ page: number })}
          onPageSize={(size) => open({ page: 1, pageSize: size })}
        />
      )}
    </div>
  )
}
