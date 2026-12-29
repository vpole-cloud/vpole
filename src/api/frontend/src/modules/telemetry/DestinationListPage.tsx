// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { readListQuery } from '../../data/listQuery'
import { Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { DeliveryCell, deliveryMeaning } from './DeliveryState'
import { destinationKind, telemetryList, telemetryType } from './pages'
import type { TelemetryDestination } from './types'
import { usageText } from './usage'
import { useDestinationsPage } from './useDestinations'

const hiddenGroups = <span className="field__hint">Groups that you cannot see</span>

export function DestinationListPage() {
  const { api, tenant, navigation } = useAppServices()
  const { pageNumber, pageSize } = readListQuery(navigation.search, 20)
  const query = useDestinationsPage(pageNumber, pageSize)
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: Boolean(api.tenantId),
  })
  const groupName = (id: string) => groups.items.find((group) => group.id === id)?.name
  const items = query.resource?.items ?? []
  const lastPage = Math.max(1, Math.ceil((query.resource?.totalCount ?? 0) / pageSize))
  useEffect(() => {
    if (query.status === 'success' && query.isCurrent && pageNumber > lastPage) {
      const params = new URLSearchParams(navigation.search)
      params.set('page', String(lastPage))
      navigation.setSearch(params, { replace: true })
    }
  }, [query.status, query.isCurrent, pageNumber, lastPage, navigation])
  const open = (page: number, size = pageSize) => {
    const params = new URLSearchParams(navigation.search)
    params.set('page', String(page))
    params.set('pageSize', String(size))
    navigation.setSearch(params)
  }
  const state = listState(query, items.length, {
    laterPage: pageNumber > 1,
    total: query.resource?.totalCount,
  })
  const users = ({ usedBy }: TelemetryDestination) =>
    usedBy ? (usageText(usedBy, groupName) ?? hiddenGroups) : '—'
  const tools = showsListTools(state, query)
  const createHref = navigation.resourceHref({
    resourceTypeId: telemetryType,
    resourceId: 'create',
  })
  return (
    <div className="page">
      <PageHeader
        title={telemetryList}
        actions={
          tools &&
          mayCreate(tenant, destinationKind) && (
            <a className="button button--primary" href={createHref}>
              {destinationKind.create.label}
            </a>
          )
        }
      >
        {/* An empty list says it in its own message. */}
        {tools && 'Where logs, metrics and traces of services go.'}
      </PageHeader>
      <ResourceList
        kind={destinationKind}
        state={state}
        read={query}
        items={items}
        onFirstPage={() => open(1)}
        create={{ href: createHref }}
        table={{
          label: 'Telemetry destinations',
          itemKey: (item) => item.id,
          rowTestId: (item) => `resource-row-${item.id}`,
          columns: [
            {
              id: 'name',
              label: 'Destination',
              render: (item) => (
                <>
                  <a
                    href={navigation.resourceHref({
                      resourceTypeId: telemetryType,
                      resourceId: item.id,
                    })}
                  >
                    {item.name}
                  </a>
                  <small className="ui-table__long">{item.settings.endpoint}</small>
                  <small className="narrow-only">{groupName(item.resourceGroupId)}</small>
                  <small className="narrow-only">{users(item)}</small>
                </>
              ),
            },
            {
              id: 'group',
              label: 'Group',
              wideOnly: true,
              render: (item) => groupName(item.resourceGroupId) ?? '—',
            },
            {
              id: 'users',
              label: 'Used by',
              wideOnly: true,
              render: users,
            },
            {
              id: 'delivery',
              label: 'Delivery',
              render: (item) =>
                item.delivery && (
                  <DeliveryCell
                    delivery={item.delivery}
                    sendsHeaders={item.settings.headers.length > 0}
                  />
                ),
            },
          ],
        }}
      />
      {state === 'rows' && <p className="field__hint">{deliveryMeaning}</p>}
      {(state === 'rows' || pageNumber > 1) && (
        <Pagination
          label="Destinations"
          page={query.resource}
          pageNumber={pageNumber}
          pageSize={pageSize}
          onPage={open}
          onPageSize={(size) => open(1, size)}
        />
      )}
    </div>
  )
}
