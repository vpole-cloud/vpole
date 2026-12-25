// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { gitOpsSourceResourceType } from '../../data/gitOps'
import { useState } from 'react'
import type { GitOpsSource, Page } from './types'
import { useAppServices } from '../../shell/AppContext'
import { Button, StatusBadge } from '../../ui/components'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import type { WorkspaceActions } from '../../ui/ResourceWorkspace'
import { fetchSources } from './api'
import { PageControls } from './PageControls'
import { sourceExecuting, sourceLabel, type GitOpsSection } from './model'
import { useGitOpsQuery } from './useGitOpsQuery'
import { gitOpsPermissions } from './permissions'

const sources = {
  one: 'Git source',
  many: 'Git sources',
  purpose: 'A Git source keeps resources equal to the files in a repository.',
  create: { label: 'New source', permission: gitOpsPermissions.manage },
} satisfies ListKind

export function GitOpsCatalog({
  active,
  actions,
}: {
  active: boolean
  actions: WorkspaceActions<GitOpsSection>
}) {
  const { tenant, navigation } = useAppServices()
  const [page, setPage] = useState(1)
  const query = useGitOpsQuery<Page<GitOpsSource>>(
    ['sources', page],
    active,
    (value) => (value?.items.some(sourceExecuting) ? 5000 : 20000),
    (api, signal) => fetchSources(api, page, signal),
  )
  const state = listState(query, query.resource?.items.length ?? 0, { laterPage: page > 1 })
  const tools = showsListTools(state, query, page > 1)
  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Delivery</p>
          <h1>GitOps sources</h1>
          <p>Repository configuration, execution and reviewed lifecycle.</p>
        </div>
        <div className="row-actions">
          <Button onClick={() => void query.refresh()}>Refresh sources</Button>
          {tools && mayCreate(tenant, sources) && (
            <Button variant="primary" onClick={() => actions.open('create')}>
              {sources.create.label}
            </Button>
          )}
        </div>
      </header>
      <ResourceList
        kind={sources}
        state={state}
        read={query}
        items={query.resource?.items}
        onFirstPage={() => setPage(1)}
        create={{ onClick: () => actions.open('create') }}
        table={{
          label: 'GitOps sources',
          itemKey: (item) => item.id,
          rowTestId: (item) => `resource-row-${item.id}`,
          columns: [
            {
              id: 'source',
              label: 'Source',
              render: (source) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: gitOpsSourceResourceType,
                    resourceId: source.id,
                  })}
                  onClick={(event) => {
                    if (event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
                      event.preventDefault()
                      actions.loaded(source.id, sourceLabel(source))
                      actions.open(source.id)
                    }
                  }}
                >
                  {sourceLabel(source)}
                </a>
              ),
            },
            { id: 'activity', label: 'Activity', render: (source) => source.activity },
            {
              id: 'status',
              label: 'Execution',
              render: (source) => <StatusBadge>{source.status}</StatusBadge>,
            },
            {
              id: 'commits',
              label: 'Fully applied commit',
              render: (source) => source.synchronization.fullyAppliedCommit ?? 'Not applied',
            },
            {
              id: 'inventory',
              label: 'Owned / pending removal',
              render: (source) => `${source.inventory.owned} / ${source.inventory.pendingRemoval}`,
            },
          ],
        }}
      />
      {(state === 'rows' || page > 1) && (
        <PageControls label="sources" page={page} value={query.resource} onPage={setPage} />
      )}
    </section>
  )
}
