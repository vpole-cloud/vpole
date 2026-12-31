// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { fetchPostgresClusters } from '../../api'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useApiScope } from '../../data/useApiScope'
import { useNow } from '../../hooks/useNow'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { readListQuery } from '../../data/listQuery'
import { lifecycleLabel } from '../../ui/deletion/retention'
import { Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { postgresPermissions } from './permissions'
import { postgresType } from './pages'

const databases = {
  one: 'database',
  many: 'databases',
  purpose: 'PostgreSQL stores the data of your applications.',
  next: 'Create a database, then connect a service to it.',
  read: postgresPermissions.read,
  create: { label: 'New database', permission: postgresPermissions.write, context: inAnyGroup },
} satisfies ListKind

export function PostgresListPage() {
  const { api, tenant, navigation } = useAppServices()
  const origin = useApiScope(api)
  const route = readListQuery(navigation.search)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'inventory', route.pageNumber, route.pageSize],
    enabled: Boolean(tenant.active),
    keepPrevious: true,
    interval: 60000,
    realtime: resourceInterests('postgres', api.tenantId),
    load: (signal) =>
      fetchPostgresClusters(
        api.baseUrl,
        origin.credential(),
        api.tenantId,
        signal,
        route.pageNumber,
        route.pageSize,
      ),
  })
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const inventory = {
    ...query,
    page: query.resource,
    items: query.resource?.items ?? [],
    isCurrentPage: query.isCurrent,
  }
  const now = useNow(inventory.items.some(({ lifecycle }) => lifecycle === 'Deleting'))
  const lastPage = Math.max(1, Math.ceil((inventory.page?.totalCount ?? 0) / route.pageSize))
  useEffect(() => {
    if (inventory.status === 'success' && inventory.isCurrentPage && route.pageNumber > lastPage) {
      const params = new URLSearchParams(navigation.search)
      params.set('page', String(lastPage))
      navigation.setSearch(params, { replace: true })
    }
  }, [inventory.status, inventory.isCurrentPage, route.pageNumber, lastPage, navigation])
  const page = (pageNumber: number, pageSize = route.pageSize) => {
    const params = new URLSearchParams(navigation.search)
    params.set('page', String(pageNumber))
    params.set('pageSize', String(pageSize))
    navigation.setSearch(params)
  }
  const state = listState(query, inventory.items.length, {
    laterPage: route.pageNumber > 1,
    total: inventory.page?.totalCount,
  })
  const createHref = navigation.href('postgres', 'create')
  const create = showsListTools(state, query) && mayCreate(tenant, databases) && (
    <a className="button button--primary" href={createHref}>
      {databases.create.label}
    </a>
  )
  return (
    <div className="page">
      <PageHeader title="PostgreSQL databases" actions={create}>
        Each database is one CloudNativePG cluster.
      </PageHeader>
      <ResourceList
        kind={databases}
        state={state}
        read={query}
        items={inventory.items}
        create={{ href: createHref }}
        onFirstPage={() => page(1)}
        table={{
          label: 'PostgreSQL databases',
          itemKey: (cluster) => cluster.id,
          rowTestId: (cluster) => `resource-row-${cluster.id}`,
          columns: [
            {
              id: 'name',
              label: 'Database',
              render: (cluster) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: postgresType,
                    resourceId: cluster.id,
                  })}
                >
                  {cluster.name}
                </a>
              ),
            },
            {
              id: 'status',
              label: 'Status',
              render: (cluster) => (
                <ResourceStatus
                  stopsWhenDeleted
                  lifecycle={lifecycleLabel(cluster, now)}
                  placement={cluster.placement}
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
              id: 'version',
              label: 'Version',
              render: (cluster) => `PostgreSQL ${cluster.spec.version}`,
            },
            {
              id: 'size',
              label: 'Capacity',
              render: (cluster) =>
                cluster.spec.instances === 1
                  ? `1 instance · ${cluster.spec.storage} GiB`
                  : `${cluster.spec.instances} instances · ${cluster.spec.storage} GiB each`,
            },
          ],
        }}
      />
      {(inventory.page?.totalCount ?? 0) > 0 && (
        <Pagination
          label="PostgreSQL"
          page={inventory.page}
          pageNumber={route.pageNumber}
          pageSize={route.pageSize}
          onPage={page}
          onPageSize={(size) => page(1, size)}
        />
      )}
    </div>
  )
}
