// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { fetchRedisServices } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { readListQuery } from '../../data/listQuery'
import { lifecycleLabel } from '../../ui/deletion/retention'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { redisList, redisType } from './pages'
import { redisPermissions } from './permissions'

const redisServices = {
  one: 'Redis service',
  many: 'Redis services',
  purpose: 'Redis keeps sessions, caches and other short-lived data.',
  next: 'Create a Redis service, then connect a web service to it.',
  read: redisPermissions.read,
  create: { label: 'New Redis', permission: redisPermissions.write, context: inAnyGroup },
} satisfies ListKind

/** One page of services. The search and the page live in the address. */
export function RedisListPage() {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { pageNumber, pageSize, search } = readListQuery(navigation.search)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['redis', 'inventory', pageNumber, pageSize, search],
    enabled: Boolean(tenant.active),
    keepPrevious: true,
    interval: 60000,
    realtime: resourceInterests('redis', api.tenantId),
    load: (signal) =>
      fetchRedisServices(
        api.baseUrl,
        credential(),
        api.tenantId,
        signal,
        pageNumber,
        pageSize,
        search,
      ),
  })
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const page = query.resource
  const items = page?.items ?? []
  const now = useNow(items.some(({ lifecycle }) => lifecycle === 'Deleting'))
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
  const createHref = navigation.href('redis', 'create')
  return (
    <div className="page">
      <PageHeader
        title={redisList}
        actions={
          tools &&
          mayCreate(tenant, redisServices) && (
            <a className="button button--primary" href={createHref}>
              {redisServices.create.label}
            </a>
          )
        }
      >
        {/* An empty list says it in its own message. */}
        {tools && redisServices.purpose}
      </PageHeader>
      {tools && (
        <InventorySearch
          search={search}
          placeholder="Search Redis services"
          onSearch={(value) => open({ page: 1, search: value })}
        />
      )}
      <ResourceList
        kind={redisServices}
        state={state}
        read={query}
        items={items}
        filter={search}
        onClearFilters={() => open({ page: 1, search: '' })}
        onFirstPage={() => open({ page: 1 })}
        create={{ href: createHref }}
        table={{
          label: redisList,
          itemKey: (redis) => redis.id,
          rowTestId: (redis) => `resource-row-${redis.id}`,
          columns: [
            {
              id: 'name',
              label: 'Service',
              render: (redis) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: redisType,
                    resourceId: redis.id,
                  })}
                >
                  {redis.name}
                </a>
              ),
            },
            {
              id: 'status',
              label: 'Status',
              render: (redis) => (
                <ResourceStatus
                  stopsWhenDeleted
                  lifecycle={lifecycleLabel(redis, now)}
                  placement={redis.placement}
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
              id: 'storage',
              label: 'Storage',
              render: (redis) => `${redis.spec.storage.sizeGb} GiB`,
            },
            { id: 'tags', label: 'Tags', render: (redis) => redis.tags.join(', ') || '—' },
          ],
        }}
      />
      {(state === 'rows' || pageNumber > 1) && (
        <Pagination
          label="Redis"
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
