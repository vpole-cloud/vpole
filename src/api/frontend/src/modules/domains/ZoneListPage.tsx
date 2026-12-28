// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { fetchDomainZones } from '../../api'
import { useAppServices } from '../../shell/AppContext'
import { readListQuery } from '../../shell/workspaceState'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools } from '../../ui/listState'
import { RelativeTime } from '../../ui/RelativeTime'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import { zoneKind, zoneList, zoneManager } from './pages'
import { domainPermissions } from './permissions'
import { useDomainQuery } from './queries'

export function ZoneListPage() {
  return (
    <TenantAccessGate title={zoneList} permission={domainPermissions.read}>
      <ZoneList />
    </TenantAccessGate>
  )
}

function ZoneList() {
  const { api, tenant, navigation } = useAppServices()
  const { pageNumber, pageSize, search } = readListQuery(navigation.search)
  const query = useDomainQuery(['domains', 'zones'], (token, signal) =>
    fetchDomainZones(api.baseUrl, token, api.tenantId, signal),
  )
  // The API returns every zone at once, so the search and the pages work on the whole list.
  const all = query.resource ?? []
  const found = all.filter(({ domain }) => domain.includes(search.trim().toLowerCase()))
  const items = found.slice((pageNumber - 1) * pageSize, pageNumber * pageSize)
  const lastPage = Math.max(1, Math.ceil(found.length / pageSize))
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
    // The whole list is here, so an empty one is empty with any filter.
    filtered: Boolean(search && all.length),
    laterPage: pageNumber > 1,
    total: found.length,
  })
  const tools = showsListTools(state, query, Boolean(search))
  const createHref = navigation.href('domains', 'create')
  return (
    <div className="page">
      <PageHeader
        title={zoneList}
        actions={
          tools &&
          mayCreate(tenant, zoneKind) && (
            <a className="button button--primary" href={createHref}>
              {zoneKind.create.label}
            </a>
          )
        }
      >
        {/* An empty list says it in its own message. */}
        {tools && zoneKind.purpose}
      </PageHeader>
      {tools && (
        <InventorySearch
          search={search}
          placeholder="Search domain zones"
          onSearch={(value) => open({ page: 1, search: value })}
        />
      )}
      <ResourceList
        kind={zoneKind}
        state={state}
        read={query}
        items={items}
        filter={search}
        onClearFilters={() => open({ page: 1, search: '' })}
        onFirstPage={() => open({ page: 1 })}
        create={{ href: createHref }}
        table={{
          label: zoneList,
          itemKey: (zone) => zone.id,
          rowTestId: (zone) => `resource-row-${zone.id}`,
          columns: [
            {
              id: 'domain',
              label: 'Domain',
              render: (zone) => <a href={navigation.href('domains', zone.id)}>{zone.domain}</a>,
            },
            { id: 'addresses', label: 'Addresses', render: (zone) => zone.addressCount },
            { id: 'manager', label: 'Managed by', render: zoneManager },
            {
              id: 'updated',
              label: 'Updated',
              render: (zone) => <RelativeTime at={zone.updatedAtUtc} />,
            },
          ],
        }}
      />
      {(state === 'rows' || pageNumber > 1) && (
        <Pagination
          label="Domain zones"
          page={query.resource && { totalCount: found.length, pageNumber, pageSize }}
          pageNumber={pageNumber}
          pageSize={pageSize}
          onPage={(number) => open({ page: number })}
          onPageSize={(size) => open({ page: 1, pageSize: size })}
        />
      )}
    </div>
  )
}
