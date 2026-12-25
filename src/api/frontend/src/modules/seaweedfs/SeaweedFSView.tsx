// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { listSeaweedFS } from '../../api'
import { useScopedQuery } from '../../data/useScopedQuery'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { readResourceRoute } from '../../shell/workspaceState'
import { Button } from '../../ui/components'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceList } from '../../ui/ResourceList'
import { ResourceWorkspace, type WorkspaceActions } from '../../ui/ResourceWorkspace'
import { NewSeaweedFSView } from './SeaweedFSForm'
import { SeaweedFSResourceView } from './SeaweedFSResourceView'
import { inAnyGroup } from '../../shell/permissions'
import { seaweedFSPermissions } from './permissions'
const seaweedFSSections = ['overview', 'activity'] as const
export type SeaweedFSSection = (typeof seaweedFSSections)[number]

const instances = {
  one: 'SeaweedFS instance',
  many: 'SeaweedFS instances',
  purpose: 'SeaweedFS stores files that applications read over the S3 protocol.',
  read: seaweedFSPermissions.read,
  create: { label: 'New storage', permission: seaweedFSPermissions.write, context: inAnyGroup },
} satisfies ListKind

export function SeaweedFSView() {
  return (
    <ResourceWorkspace
      id="seaweedfs"
      label="SeaweedFS instances"
      newLabel={instances.create.label}
      sections={seaweedFSSections}
      defaultSection="overview"
      Catalog={SeaweedFSCatalog}
      Create={NewSeaweedFSView}
      Resource={SeaweedFSResourceView}
      createPermission={seaweedFSPermissions.write}
    />
  )
}

function SeaweedFSCatalog({
  actions,
  active,
}: {
  actions: WorkspaceActions<SeaweedFSSection>
  active: boolean
}) {
  const { api, tenant, navigation } = useAppServices()
  const origin = useApiScope(api)
  const route = readResourceRoute(navigation.search, seaweedFSSections, 'overview')
  const search = route.search
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['seaweedfs', 'inventory', route.pageNumber, route.pageSize, search],
    enabled: Boolean(tenant.active),
    keepPrevious: true,
    active,
    realtime: resourceInterests('seaweedfs', api.tenantId),
    load: (signal) =>
      listSeaweedFS(
        { ...api, token: origin.credential() },
        route.pageNumber,
        route.pageSize,
        search,
        signal,
      ),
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
  const find = (text: string) => {
    const params = new URLSearchParams(navigation.search)
    if (text) params.set('search', text)
    else params.delete('search')
    params.set('page', '1')
    navigation.setSearch(params)
  }
  const state = listState(query, inventory.items.length, {
    filtered: Boolean(search),
    laterPage: route.pageNumber > 1,
    total: inventory.page?.totalCount,
  })
  const tools = showsListTools(state, query, Boolean(search))
  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Data services</p>
          <h1>SeaweedFS instances</h1>
        </div>
        <div className="row-actions">
          <Button
            disabled={inventory.status === 'loading'}
            onClick={() => void inventory.refresh()}
          >
            Refresh SeaweedFS instances
          </Button>
          {tools && mayCreate(tenant, instances) && (
            <Button variant="primary" onClick={() => actions.open('create')}>
              {instances.create.label}
            </Button>
          )}
        </div>
      </header>
      {tools && (
        <InventorySearch search={search} placeholder="Search SeaweedFS instances" onSearch={find} />
      )}
      <ResourceList
        kind={instances}
        state={state}
        read={query}
        items={inventory.items}
        filter={search}
        onClearFilters={() => find('')}
        onFirstPage={() => page(1)}
        create={{ onClick: () => actions.open('create') }}
        table={{
          label: 'SeaweedFS instances',
          itemKey: (instance) => instance.id,
          rowTestId: (instance) => `resource-row-${instance.id}`,
          columns: [
            {
              id: 'name',
              label: 'Service',
              render: (instance) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: 'pole/seaweedfs',
                    resourceId: instance.id,
                  })}
                  onClick={(event) => {
                    if (!event.ctrlKey && !event.metaKey && !event.shiftKey && event.button === 0) {
                      event.preventDefault()
                      actions.loaded(instance.id, instance.name)
                      actions.open(instance.id)
                    }
                  }}
                >
                  {instance.name}
                </a>
              ),
            },
            {
              id: 'storage',
              label: 'Storage',
              render: (instance) => `${instance.spec.storage.sizeGb} GiB`,
            },
            {
              id: 'tags',
              label: 'Tags',
              render: (instance) => instance.tags.join(', ') || 'No tags',
            },
            {
              id: 'status',
              label: 'Status',
              render: (instance) => (
                <ResourceStatus lifecycle={instance.lifecycle} placement={instance.placement} />
              ),
            },
          ],
        }}
      />
      {(state === 'rows' || route.pageNumber > 1) && (
        <Pagination
          label="SeaweedFS"
          page={inventory.page}
          pageNumber={route.pageNumber}
          pageSize={route.pageSize}
          onPage={page}
          onPageSize={(size) => page(1, size)}
        />
      )}
    </section>
  )
}
