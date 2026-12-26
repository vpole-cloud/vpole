// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { RelativeTime } from '../../ui/RelativeTime'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import { fetchSources } from './api'
import './gitops.css'
import { sourceExecuting } from './model'
import { PageControls } from './PageControls'
import { sourceList } from './pages'
import { CommitLink, State } from './parts'
import { gitOpsPermissions } from './permissions'
import {
  appliedCommitLinked,
  directoryName,
  repositoryName,
  resourceCount,
  sourceWords,
  unknownState,
} from './texts'
import type { GitOpsSource, Page } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'
import { usePageNumber } from './usePageNumber'

const sources = {
  one: 'GitOps source',
  many: 'GitOps sources',
  purpose:
    'A source connects a branch with vPole: a push to the branch changes the resources that its files describe.',
  create: { label: 'New source', permission: gitOpsPermissions.manage },
} satisfies ListKind

export function SourceListPage() {
  return (
    <TenantAccessGate title={sourceList} permission={gitOpsPermissions.read}>
      <SourceList />
    </TenantAccessGate>
  )
}

function SourceList() {
  const { tenant, navigation } = useAppServices()
  const [page, open] = usePageNumber()
  const query = useGitOpsQuery<Page<GitOpsSource>>(
    ['sources', page],
    true,
    (value) => (value?.items.some(sourceExecuting) ? 5000 : 20000),
    (api, signal) => fetchSources(api, page, signal),
  )
  const state = listState(query, query.resource?.items.length ?? 0, { laterPage: page > 1 })
  const createHref = navigation.href('gitops', 'create')
  return (
    <div className="page">
      <PageHeader
        title={sourceList}
        actions={
          showsListTools(state, query, page > 1) &&
          mayCreate(tenant, sources) && (
            <a className="button button--primary" href={createHref}>
              {sources.create.label}
            </a>
          )
        }
      >
        Branches that vPole reads, and whether it has applied them.
      </PageHeader>
      <ResourceList
        kind={sources}
        state={state}
        read={query}
        items={query.resource?.items}
        create={{ href: createHref }}
        onFirstPage={() => open(1)}
        table={{
          label: 'GitOps sources',
          itemKey: (source) => source.id,
          rowTestId: (source) => `resource-row-${source.id}`,
          columns: [
            {
              id: 'source',
              label: 'Repository',
              render: (source) => (
                <div className="gitops-source-name">
                  <span className="name-with-status">
                    <a
                      href={navigation.resourceHref({
                        resourceTypeId: gitOpsSourceResourceType,
                        resourceId: source.id,
                      })}
                    >
                      {repositoryName(source.repository)}
                    </a>
                    <State words={query.failure ? unknownState : sourceWords(source)} />
                  </span>
                  <p className="field__hint">
                    {source.repository.branch} · {directoryName(source.repository)}
                  </p>
                </div>
              ),
            },
            {
              id: 'commit',
              label: 'Applied commit',
              render: (source) => {
                const { fullyAppliedCommit } = source.synchronization
                if (source.activity === 'Detached') return '—'
                return fullyAppliedCommit ? (
                  <CommitLink
                    commit={fullyAppliedCommit}
                    repository={source.repository}
                    linked={appliedCommitLinked(source)}
                  />
                ) : (
                  'None yet'
                )
              },
            },
            {
              id: 'run',
              label: 'Last run',
              render: ({ latestRun }) =>
                latestRun ? <RelativeTime at={latestRun.createdAtUtc} /> : '—',
            },
            {
              id: 'resources',
              label: 'Resources',
              render: ({ inventory: { owned, pendingRemoval } }) => (
                <>
                  {owned ? resourceCount(owned) : 'None'}
                  {pendingRemoval > 0 && (
                    <p className="field__hint">{pendingRemoval} removed from Git</p>
                  )}
                </>
              ),
            },
          ],
        }}
      />
      {(page > 1 || (state === 'rows' && query.resource?.hasMore)) && (
        <PageControls label="sources" page={page} value={query.resource} onPage={open} />
      )}
    </div>
  )
}
