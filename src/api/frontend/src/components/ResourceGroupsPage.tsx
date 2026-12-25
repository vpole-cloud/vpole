// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { canEditDesiredConfiguration } from '../data/gitOps'
import { useState } from 'react'
import { Button, ConfirmationDialog, EmptyState } from '../ui/components'
import { InventorySearch, Pagination } from '../ui/InventoryControls'
import { listState, mayCreate, showsListTools, type ListRead } from '../ui/listState'
import { ResourceLink } from '../ui/ResourceLink'
import { ResourceList } from '../ui/ResourceList'
import { useAppServices } from '../shell/AppContext'
import { resourceGroupList } from '../modules/resource-groups/listKind'
import type { LoadStatus, PaginatedResponse, ResourceGroup } from '../types'

export function ResourceGroupsPage({
  items,
  page,
  status,
  read,
  pageNumber,
  pageSize,
  search,
  canWrite,
  canDelete,
  deletingId,
  deleteError,
  onRefresh,
  onCreate,
  onOpen,
  resourceHref,
  onDelete,
  onPage,
  onPageSize,
  onSearch,
}: {
  items: ResourceGroup[]
  page: PaginatedResponse<ResourceGroup> | null
  status: LoadStatus
  /** The read behind `items`. */
  read: ListRead
  pageNumber: number
  pageSize: number
  search: string
  /** Whether the reader may change or delete this one, in its own group. */
  canWrite: (item: ResourceGroup) => boolean
  canDelete: (item: ResourceGroup) => boolean
  deletingId: string | null
  deleteError: string
  onRefresh: () => void
  onCreate: () => void
  onOpen: (id: string, edit?: boolean) => void
  resourceHref: (id: string) => string
  onDelete: (id: string) => Promise<void>
  onPage: (page: number) => void
  onPageSize: (size: number) => void
  onSearch: (search: string) => void
}) {
  const [deleting, setDeleting] = useState<ResourceGroup | null>(null)
  const { tenant } = useAppServices()
  const state = listState(read, items.length, {
    filtered: Boolean(search),
    laterPage: pageNumber > 1,
    total: page?.totalCount,
  })
  const tools = showsListTools(state, read, Boolean(search))
  return (
    <div className="resource-group-catalog">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Resource groups</p>
          <h1>Environment boundaries</h1>
          <p>Organize resources, inspect group contents and manage metadata.</p>
        </div>
        <div className="row-actions">
          <Button aria-label="Refresh resource groups" onClick={onRefresh}>
            Refresh
          </Button>
          {tools && mayCreate(tenant, resourceGroupList) && (
            <Button variant="primary" onClick={onCreate}>
              {resourceGroupList.create.label}
            </Button>
          )}
        </div>
      </header>
      <section className="panel">
        <div className="panel__header">
          <h2 className="panel__title">All resource groups</h2>
          <span className="panel__meta">{page?.totalCount ?? 0} groups</span>
        </div>
        {tools && (
          <InventorySearch search={search} placeholder="Find a group by name" onSearch={onSearch} />
        )}
        <ResourceList
          kind={resourceGroupList}
          state={state}
          read={read}
          items={items}
          filter={search}
          onClearFilters={() => onSearch('')}
          onFirstPage={() => onPage(1)}
          create={{ onClick: onCreate }}
          table={{
            label: 'Resource group inventory',
            itemKey: (group) => group.id,
            rowTestId: (group) => `resource-row-${group.id}`,
            columns: [
              {
                id: 'name',
                label: 'Group',
                render: (group) => (
                  <>
                    <ResourceLink href={resourceHref(group.id)} onNavigate={() => onOpen(group.id)}>
                      {group.name}
                    </ResourceLink>
                    <small>{group.description || 'No description'}</small>
                  </>
                ),
              },
              { id: 'resources', label: 'Resources', render: (group) => group.resourceCount },
              { id: 'tags', label: 'Tags', render: (group) => group.tags.join(', ') || 'No tags' },
              {
                id: 'actions',
                label: 'Actions',
                render: (group) => (
                  <div className="row-actions">
                    <Button
                      onClick={() =>
                        onOpen(group.id, canEditDesiredConfiguration(canWrite(group), group.gitOps))
                      }
                    >
                      {canEditDesiredConfiguration(canWrite(group), group.gitOps)
                        ? 'Edit'
                        : 'Inspect'}
                    </Button>
                    <Button
                      variant="danger"
                      disabled={
                        status !== 'success' ||
                        !canEditDesiredConfiguration(canDelete(group), group.gitOps) ||
                        deletingId === group.id
                      }
                      aria-label={`Delete ${group.name}`}
                      onClick={() => setDeleting(group)}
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
            label="Groups"
            page={page}
            pageNumber={pageNumber}
            pageSize={pageSize}
            onPage={onPage}
            onPageSize={onPageSize}
          />
        )}
      </section>
      {deleting && (
        <ConfirmationDialog
          title={`Delete ${deleting.name}?`}
          confirmLabel="Delete group"
          busy={deletingId === deleting.id}
          confirmDisabled={
            status !== 'success' ||
            !items.some(
              (row) =>
                row.id === deleting.id && canEditDesiredConfiguration(canDelete(row), row.gitOps),
            )
          }
          onCancel={() => setDeleting(null)}
          onConfirm={async () => {
            if (
              status !== 'success' ||
              !items.some(
                (row) =>
                  row.id === deleting.id && canEditDesiredConfiguration(canDelete(row), row.gitOps),
              )
            )
              return
            try {
              await onDelete(deleting.id)
              setDeleting(null)
            } catch {
              /* The API failure remains visible. */
            }
          }}
        >
          <p>
            A group can be deleted only after its resources and deployments are removed. An open
            metadata draft will be discarded.
          </p>
          <p>
            Roles in this group end. A member without another role leaves the tenant and keeps their
            account, and a pending invitation without another role is revoked.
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
