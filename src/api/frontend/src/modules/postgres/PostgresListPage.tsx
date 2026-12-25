// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { fetchPostgresClusters } from '../../api'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useApiScope } from '../../data/useApiScope'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { readListQuery } from '../../shell/workspaceState'
import { Button, DataTable, EmptyState, Notice } from '../../ui/components'
import { Pagination } from '../../ui/InventoryControls'
import { ResourceStatus } from '../../ui/PlacementSummary'
import { PageHeader } from '../../ui/ResourcePage'
import { postgresPermissions } from './permissions'
import { postgresType } from './pages'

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
  const create = tenant.can(postgresPermissions.write, inAnyGroup) && (
    <a className="button button--primary" href={navigation.href('postgres', 'create')}>
      New database
    </a>
  )
  return (
    <div className="page">
      <PageHeader title="PostgreSQL databases" actions={create}>
        Each database is one CloudNativePG cluster on one deployment target.
      </PageHeader>
      {inventory.error && inventory.items.length > 0 && (
        <Notice tone="error">
          {inventory.error} Previously fetched rows remain visible.{' '}
          <Button onClick={() => void inventory.refresh()}>Try again</Button>
        </Notice>
      )}
      {!inventory.items.length ? (
        inventory.error ? (
          <EmptyState title="Unable to load databases." error>
            <p>{inventory.error}</p>
            <Button onClick={() => void inventory.refresh()}>Try again</Button>
          </EmptyState>
        ) : inventory.isInitialLoading ? (
          <EmptyState title="Loading databases…" />
        ) : (
          <EmptyState title="No PostgreSQL databases yet.">
            <p>
              {create
                ? 'Create a database, then connect a web service to it.'
                : 'Your access lets you view databases, but not create them.'}
            </p>
            {create}
          </EmptyState>
        )
      ) : (
        <DataTable
          label="PostgreSQL databases"
          items={inventory.items}
          itemKey={(cluster) => cluster.id}
          rowTestId={(cluster) => `resource-row-${cluster.id}`}
          columns={[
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
                <ResourceStatus lifecycle={cluster.lifecycle} placement={cluster.placement} />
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
          ]}
        />
      )}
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
