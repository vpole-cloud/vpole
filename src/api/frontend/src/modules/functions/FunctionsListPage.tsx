// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { readListQuery } from '../../data/listQuery'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { InventorySearch, Pagination } from '../../ui/InventoryControls'
import { listState, mayCreate, showsListTools } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { fetchFunctions } from './api'
import { FunctionStatus } from './FunctionStatus'
import { functionList } from './listKind'
import { handlersText } from './model'
import { functionsTitle, functionType } from './pages'
import type { FunctionApp } from './types'
import './functions.css'

/** One page of functions. The search and the page live in the address. */
export function FunctionsListPage() {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { pageNumber, pageSize, search } = readListQuery(navigation.search)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'inventory', pageNumber, pageSize, search],
    enabled: Boolean(tenant.active),
    keepPrevious: true,
    // The server sends no events about functions.
    interval: 20000,
    load: (signal) =>
      fetchFunctions(
        api.baseUrl,
        { pageNumber, pageSize, search },
        credential(),
        api.tenantId,
        signal,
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
  const groupLink = ({ resourceGroupId }: FunctionApp) => (
    <a
      href={navigation.resourceHref({
        resourceTypeId: 'pole/resource-group',
        resourceId: resourceGroupId,
      })}
    >
      {groups.items.find((group) => group.id === resourceGroupId)?.name ??
        (groups.isInitialLoading ? 'Loading…' : resourceGroupId)}
    </a>
  )
  const state = listState(query, items.length, {
    filtered: Boolean(search),
    laterPage: pageNumber > 1,
    total: page?.totalCount,
  })
  const tools = showsListTools(state, query, Boolean(search))
  const createHref = navigation.href('functions', 'create')
  return (
    <div className="page">
      <PageHeader
        title={functionsTitle}
        actions={
          tools &&
          mayCreate(tenant, functionList) && (
            <a className="button button--primary" href={createHref}>
              {functionList.create.label}
            </a>
          )
        }
      >
        {/* An empty list says it in its own message. */}
        {tools && functionList.purpose}
      </PageHeader>
      {tools && (
        <InventorySearch
          search={search}
          placeholder="Find by name"
          onSearch={(value) => open({ page: 1, search: value })}
        />
      )}
      <ResourceList
        kind={functionList}
        state={state}
        read={query}
        items={items}
        filter={search}
        onClearFilters={() => open({ page: 1, search: '' })}
        onFirstPage={() => open({ page: 1 })}
        create={{ href: createHref }}
        table={{
          label: functionsTitle,
          itemKey: (item) => item.id,
          rowTestId: (item) => `resource-row-${item.id}`,
          columns: [
            {
              id: 'name',
              label: 'Function',
              render: (item) => (
                <>
                  <a
                    href={navigation.resourceHref({
                      resourceTypeId: functionType,
                      resourceId: item.id,
                    })}
                  >
                    {item.name}
                  </a>
                  <small className="narrow-only">in {groupLink(item)}</small>
                  {item.gitOps && <p className="field__hint function-note">Managed by Git</p>}
                </>
              ),
            },
            {
              id: 'status',
              label: 'Status',
              render: (item) => <FunctionStatus status={item.status} />,
            },
            {
              id: 'handlers',
              label: 'Handlers',
              render: ({ handlerCounts }) =>
                handlerCounts ? (
                  <>
                    {handlersText(handlerCounts)}
                    {!handlerCounts.isActive && (
                      <p className="field__hint function-note">
                        In release {handlerCounts.revisionNumber}, which is not live
                      </p>
                    )}
                  </>
                ) : (
                  'No release yet'
                ),
            },
            {
              id: 'group',
              label: 'Resource group',
              wideOnly: true,
              render: groupLink,
            },
          ],
        }}
      />
      {(page?.totalCount ?? 0) > 0 && (
        <Pagination
          label={functionsTitle}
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
