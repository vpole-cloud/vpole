// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { fetchRedisServices } from '../../api'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useApiScope } from '../../data/useApiScope'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { readResourceRoute } from '../../shell/workspaceState'
import { Button } from '../../ui/components'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceList } from '../../ui/ResourceList'
import { ResourceWorkspace, type WorkspaceActions } from '../../ui/ResourceWorkspace'
import { NewRedisView } from './RedisForm'
import { RedisResourceView } from './RedisResourceView'
import { redisSections, type RedisSection } from './workspaceState'
import { inAnyGroup } from '../../shell/permissions'
import { redisPermissions } from './permissions'

const redisServices = {
  one: 'Redis service',
  many: 'Redis services',
  purpose: 'Redis keeps sessions, caches and other short-lived data.',
  read: redisPermissions.read,
  create: { label: 'New Redis', permission: redisPermissions.write, context: inAnyGroup },
} satisfies ListKind

export function RedisView() {
  return (
    <ResourceWorkspace
      id="redis"
      label="Redis services"
      newLabel={redisServices.create.label}
      sections={redisSections}
      defaultSection="overview"
      Catalog={RedisCatalog}
      Create={NewRedisView}
      Resource={RedisResourceView}
      createPermission={redisPermissions.write}
    />
  )
}

function RedisCatalog({
  actions,
  active,
}: {
  actions: WorkspaceActions<RedisSection>
  active: boolean
}) {
  const { api, tenant, navigation } = useAppServices()
  const origin = useApiScope(api)
  const route = readResourceRoute(navigation.search, redisSections, 'overview')
  const search = route.search
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['redis', 'inventory', route.pageNumber, route.pageSize, search],
    enabled: Boolean(tenant.active),
    keepPrevious: true,
    active,
    realtime: resourceInterests('redis', api.tenantId),
    load: (signal) =>
      fetchRedisServices(
        api.baseUrl,
        origin.credential(),
        api.tenantId,
        signal,
        route.pageNumber,
        route.pageSize,
        search,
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
          <h1>Redis services</h1>
          <p>Provision one persistent Redis instance on one deployment target.</p>
        </div>
        <div className="row-actions">
          <Button
            disabled={inventory.status === 'loading'}
            onClick={() => void inventory.refresh()}
          >
            Refresh Redis services
          </Button>
          {tools && mayCreate(tenant, redisServices) && (
            <Button variant="primary" onClick={() => actions.open('create')}>
              {redisServices.create.label}
            </Button>
          )}
        </div>
      </header>
      {tools && (
        <InventorySearch search={search} placeholder="Search Redis services" onSearch={find} />
      )}
      <ResourceList
        kind={redisServices}
        state={state}
        read={query}
        items={inventory.items}
        filter={search}
        onClearFilters={() => find('')}
        onFirstPage={() => page(1)}
        create={{ onClick: () => actions.open('create') }}
        table={{
          label: 'Redis services',
          itemKey: (redis) => redis.id,
          rowTestId: (redis) => `resource-row-${redis.id}`,
          columns: [
            {
              id: 'name',
              label: 'Service',
              render: (redis) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: 'pole/redis',
                    resourceId: redis.id,
                  })}
                  onClick={(event) => {
                    if (!event.ctrlKey && !event.metaKey && !event.shiftKey && event.button === 0) {
                      event.preventDefault()
                      actions.loaded(redis.id, redis.name)
                      actions.open(redis.id)
                    }
                  }}
                >
                  {redis.name}
                </a>
              ),
            },
            {
              id: 'storage',
              label: 'Storage',
              render: (redis) => `${redis.spec.storage.sizeGb} GiB`,
            },
            { id: 'tags', label: 'Tags', render: (redis) => redis.tags.join(', ') || 'No tags' },
            {
              id: 'status',
              label: 'Status',
              render: (redis) => (
                <ResourceStatus lifecycle={redis.lifecycle} placement={redis.placement ?? null} />
              ),
            },
          ],
        }}
      />
      {(state === 'rows' || route.pageNumber > 1) && (
        <Pagination
          label="Redis"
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
