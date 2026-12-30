// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { fetchWebServices } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { readListQuery } from '../../data/listQuery'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { webServiceList } from './listKind'
import { webServicesTitle, webServiceType } from './pages'
import { ServiceStatus } from './ServiceStatus'

/** One page of services. The search and the page live in the address. */
export function WebServicesListPage() {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { pageNumber, pageSize, search } = readListQuery(navigation.search)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['web-services', 'inventory', pageNumber, pageSize, search],
    enabled: Boolean(tenant.active),
    keepPrevious: true,
    interval: 60000,
    realtime: [
      { topic: 'web-services', tenantId: api.tenantId },
      { topic: 'operations', tenantId: api.tenantId },
      { topic: 'workspace-inventory', tenantId: api.tenantId },
    ],
    load: (signal) =>
      fetchWebServices(api.baseUrl, credential(), api.tenantId, signal, {
        pageNumber,
        pageSize,
        search,
      }),
  })
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const page = query.resource
  const items = page?.items ?? []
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
  const createHref = navigation.href('web-services', 'create')
  return (
    <div className="page">
      <PageHeader
        title={webServicesTitle}
        actions={
          tools &&
          mayCreate(tenant, webServiceList) && (
            <a className="button button--primary" href={createHref}>
              {webServiceList.create.label}
            </a>
          )
        }
      >
        {/* An empty list says it in its own message. */}
        {tools && webServiceList.purpose}
      </PageHeader>
      {tools && (
        <InventorySearch
          search={search}
          placeholder="Find by name or service ID"
          onSearch={(value) => open({ page: 1, search: value })}
        />
      )}
      <ResourceList
        kind={webServiceList}
        state={state}
        read={query}
        items={items}
        filter={search}
        onClearFilters={() => open({ page: 1, search: '' })}
        onFirstPage={() => open({ page: 1 })}
        create={{ href: createHref }}
        table={{
          label: webServicesTitle,
          itemKey: (service) => service.id,
          rowTestId: (service) => `resource-row-${service.id}`,
          columns: [
            {
              id: 'name',
              label: 'Service',
              render: (service) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: webServiceType,
                    resourceId: service.id,
                  })}
                >
                  {service.name}
                </a>
              ),
            },
            {
              id: 'status',
              label: 'Status',
              render: (service) => <ServiceStatus service={service} />,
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
              id: 'address',
              label: 'Address',
              render: ({ exposure, placement, spec }) => {
                const hostname = placement?.ingress?.hostnames[0]
                return exposure.mode === 'Public' && hostname ? (
                  <a href={`https://${hostname}`} target="_blank" rel="noopener noreferrer">
                    {hostname}
                  </a>
                ) : exposure.mode === 'Public' ? (
                  'No address yet'
                ) : spec.config.portMappings.length ? (
                  'Private'
                ) : (
                  'No ports'
                )
              },
            },
            {
              id: 'instances',
              label: 'Instances',
              render: ({ placement }) => placement?.fixedReplicas ?? 'Not known',
            },
          ],
        }}
      />
      {(page?.totalCount ?? 0) > 0 && (
        <Pagination
          label={webServicesTitle}
          page={page}
          pageNumber={pageNumber}
          pageSize={pageSize}
          onPage={(value) => open({ page: value })}
          onPageSize={(value) => open({ page: 1, pageSize: value })}
        />
      )}
    </div>
  )
}
