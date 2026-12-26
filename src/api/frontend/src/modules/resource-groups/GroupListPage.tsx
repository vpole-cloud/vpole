// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { readListQuery } from '../../shell/workspaceState'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { resourceGroupList } from './listKind'
import { useResourceGroupInventory } from './useResourceGroups'

export function GroupListPage() {
  const { api, tenant, navigation } = useAppServices()
  const route = readListQuery(navigation.search, 20)
  const inventory = useResourceGroupInventory(api, route.pageNumber, route.pageSize, route.search)
  const show = (values: { page?: number; pageSize?: number; search?: string }) => {
    const params = new URLSearchParams(navigation.search)
    params.set('page', String(values.page ?? 1))
    params.set('pageSize', String(values.pageSize ?? route.pageSize))
    const search = values.search ?? route.search
    if (search) params.set('search', search)
    else params.delete('search')
    navigation.setSearch(params)
  }
  const lastPage = Math.max(1, Math.ceil((inventory.page?.totalCount ?? 0) / route.pageSize))
  useEffect(() => {
    if (inventory.status === 'success' && inventory.isCurrentPage && route.pageNumber > lastPage) {
      const params = new URLSearchParams(navigation.search)
      params.set('page', String(lastPage))
      navigation.setSearch(params, { replace: true })
    }
  }, [inventory.status, inventory.isCurrentPage, route.pageNumber, lastPage, navigation])
  const state = listState(inventory, inventory.items.length, {
    filtered: Boolean(route.search),
    laterPage: route.pageNumber > 1,
    total: inventory.page?.totalCount,
  })
  const tools = showsListTools(state, inventory, Boolean(route.search))
  const createHref = navigation.href('resource-groups', 'create')
  return (
    <div className="page">
      <PageHeader
        title="Resource groups"
        actions={
          tools &&
          mayCreate(tenant, resourceGroupList) && (
            <a className="button button--primary" href={createHref}>
              {resourceGroupList.create.label}
            </a>
          )
        }
      >
        {/* The message of an empty list says the same. */}
        {state !== 'nothing' &&
          'A group keeps the parts of one application together. Members can get a role in one group.'}
      </PageHeader>
      {tools && (
        <InventorySearch
          search={route.search}
          placeholder="Find a group by name"
          onSearch={(search) => show({ search })}
        />
      )}
      <ResourceList
        kind={resourceGroupList}
        state={state}
        read={inventory}
        items={inventory.items}
        filter={route.search}
        onClearFilters={() => show({ search: '' })}
        onFirstPage={() => show({ page: 1 })}
        create={{ href: createHref }}
        table={{
          label: 'Resource groups',
          itemKey: (group) => group.id,
          rowTestId: (group) => `resource-row-${group.id}`,
          columns: [
            {
              id: 'name',
              label: 'Group',
              render: (group) => (
                <>
                  <a href={navigation.href('resource-groups', group.id)}>{group.name}</a>
                  {group.description && <small>{group.description}</small>}
                </>
              ),
            },
            {
              id: 'resources',
              label: 'Resources',
              render: (group) => group.resourceCount || 'Empty',
            },
            { id: 'tags', label: 'Tags', render: (group) => group.tags.join(', ') || '—' },
          ],
        }}
      />
      {(inventory.page?.totalCount ?? 0) > 0 && (
        <Pagination
          label="Groups"
          page={inventory.page}
          pageNumber={route.pageNumber}
          pageSize={route.pageSize}
          onPage={(page) => show({ page })}
          onPageSize={(pageSize) => show({ pageSize })}
        />
      )}
    </div>
  )
}
