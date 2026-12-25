// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { imageDescription } from '../modules/web-services/imageModel'
import { canEditDesiredConfiguration } from '../data/gitOps'
import { useState } from 'react'
import { Button, ConfirmationDialog, EmptyState, StatusBadge } from '../ui/components'
import { InventorySearch, Pagination } from '../ui/InventoryControls'
import { listState, mayCreate, showsListTools, type ListRead } from '../ui/listState'
import { ResourceLink } from '../ui/ResourceLink'
import { ResourceList } from '../ui/ResourceList'
import { useAppServices } from '../shell/AppContext'
import { webServiceList } from '../modules/web-services/listKind'
import type { LoadStatus, PaginatedResponse, ResourceGroup, WebService } from '../types'

export function WebServicesPage({
  items,
  resourceGroups,
  status,
  read,
  page,
  pageNumber,
  pageSize,
  search,
  onPage,
  onPageSize,
  onSearch,
  deletingId,
  deleteError,
  canWrite,
  canDelete,
  onRefresh,
  onCreate,
  onOpen,
  resourceHref,
  onDelete,
}: {
  items: WebService[]
  resourceGroups: ResourceGroup[]
  status: LoadStatus
  /** The read behind `items`. */
  read: ListRead
  deletingId: string | null
  page: PaginatedResponse<WebService> | null
  pageNumber: number
  pageSize: number
  search: string
  onPage: (pageNumber: number) => void
  onPageSize: (pageSize: number) => void
  onSearch: (search: string) => void
  deleteError?: string
  /** Whether the reader may change or delete this one, in its own group. */
  canWrite: (item: WebService) => boolean
  canDelete: (item: WebService) => boolean
  onRefresh: () => void
  onCreate: () => void
  onOpen: (id: string, edit?: boolean) => void
  resourceHref: (id: string) => string
  onDelete: (item: WebService) => Promise<void>
}) {
  const [deleteCandidate, setDeleteCandidate] = useState<WebService | null>(null)
  const { tenant } = useAppServices()
  const state = listState(read, items.length, {
    filtered: Boolean(search),
    laterPage: pageNumber > 1,
    total: page?.totalCount,
  })
  const tools = showsListTools(state, read, Boolean(search))

  return (
    <div className="web-service-catalog">
      <header className="ui-page-header">
        <div>
          <h1>Web services</h1>
          <p>Open a service to inspect its configuration, deployments and builds.</p>
        </div>
        <div className="row-actions">
          <Button aria-label="Refresh web services" onClick={onRefresh}>
            Refresh
          </Button>
          {tools && mayCreate(tenant, webServiceList) && (
            <Button variant="primary" onClick={onCreate}>
              {webServiceList.create.label}
            </Button>
          )}
        </div>
      </header>
      <section className="panel resource-groups-list-panel">
        <div className="panel__header">
          <h2 className="panel__title">All web services</h2>
          <span className="panel__meta">
            {page ? `${page.totalCount} service${page.totalCount === 1 ? '' : 's'}` : 'Inventory'}
          </span>
        </div>
        {tools && (
          <InventorySearch
            search={search}
            placeholder="Find by name or service ID"
            onSearch={onSearch}
          />
        )}
        <ResourceList
          kind={webServiceList}
          state={state}
          read={read}
          items={items}
          filter={search}
          onClearFilters={() => onSearch('')}
          onFirstPage={() => onPage(1)}
          create={{ onClick: onCreate }}
          table={{
            label: 'Web service inventory',
            itemKey: (item) => item.id,
            rowTestId: (item) => `resource-row-${item.id}`,
            columns: [
              {
                id: 'name',
                label: 'Service',
                render: (item) => (
                  <>
                    <ResourceLink href={resourceHref(item.id)} onNavigate={() => onOpen(item.id)}>
                      {item.name}
                    </ResourceLink>
                    <small>
                      {resourceGroups.find((group) => group.id === item.resourceGroupId)?.name ??
                        'Unknown group'}
                    </small>
                  </>
                ),
              },
              {
                id: 'image',
                label: 'Image',
                render: (item) => <code>{imageDescription(item.spec)}</code>,
              },
              {
                id: 'placement',
                label: 'Deployments',
                render: (item) => (
                  <>
                    <StatusBadge>
                      {item.deployments.length} target{item.deployments.length === 1 ? '' : 's'}
                    </StatusBadge>
                    <small>{item.exposure.mode}</small>
                  </>
                ),
              },
              {
                id: 'actions',
                label: 'Actions',
                render: (item) => (
                  <div className="row-actions">
                    <Button
                      onClick={() =>
                        onOpen(item.id, canEditDesiredConfiguration(canWrite(item), item.gitOps))
                      }
                    >
                      {canEditDesiredConfiguration(canWrite(item), item.gitOps)
                        ? 'Edit'
                        : 'Inspect'}
                    </Button>
                    <Button
                      variant="danger"
                      disabled={
                        status !== 'success' ||
                        deletingId === item.id ||
                        !canEditDesiredConfiguration(canDelete(item), item.gitOps)
                      }
                      aria-label={`Delete ${item.name}`}
                      onClick={() => setDeleteCandidate(item)}
                    >
                      Delete
                    </Button>
                  </div>
                ),
              },
            ],
          }}
        />
        {(state === 'rows' || pageNumber > 1) && (
          <Pagination
            label="Services"
            page={page}
            pageNumber={pageNumber}
            pageSize={pageSize}
            onPage={onPage}
            onPageSize={onPageSize}
          />
        )}
      </section>
      {deleteCandidate && (
        <ConfirmationDialog
          title={`Delete ${deleteCandidate.name}?`}
          confirmLabel="Delete service"
          busy={deletingId === deleteCandidate.id}
          confirmDisabled={
            status !== 'success' ||
            !items.some(
              (row) =>
                row.id === deleteCandidate.id &&
                canEditDesiredConfiguration(canDelete(row), row.gitOps),
            )
          }
          onCancel={() => setDeleteCandidate(null)}
          onConfirm={async () => {
            if (
              status !== 'success' ||
              !items.some(
                (row) =>
                  row.id === deleteCandidate.id &&
                  canEditDesiredConfiguration(canDelete(row), row.gitOps),
              )
            )
              return
            try {
              await onDelete(deleteCandidate)
              setDeleteCandidate(null)
            } catch {
              /* The manager exposes the API failure below. */
            }
          }}
        >
          <p>
            This requests deletion of the service and its deployments. Any open draft for this
            service will be discarded.
          </p>
          {deleteError && (
            <EmptyState title="Deletion failed." error>
              {deleteError}
            </EmptyState>
          )}
        </ConfirmationDialog>
      )}
    </div>
  )
}
