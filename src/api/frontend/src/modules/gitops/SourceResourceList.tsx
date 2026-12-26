// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { listState, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { fetchResources } from './api'
import { safeCode, sourceInterval } from './model'
import { PageControls } from './PageControls'
import { newPlan, taskQuery } from './pages'
import { ResourceName, State } from './parts'
import { previewActivityAllowed } from './previewModel'
import { resourceWords } from './texts'
import type { GitOpsSource } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'
import { usePageNumber } from './usePageNumber'

const resources = {
  one: 'resource',
  many: 'resources',
  purpose: 'The resources that the files of the branch describe. Git is the place to change them.',
} satisfies ListKind

export function SourceResourceList({
  source,
  canManage,
}: {
  source: GitOpsSource
  canManage: boolean
}) {
  const { navigation } = useAppServices()
  const [page, setPage] = usePageNumber()
  const read = useGitOpsQuery(
    ['resources', source.id, page],
    true,
    sourceInterval(source),
    (api, signal) => fetchResources(api, { sourceId: source.id, page }, signal),
  )
  const items = read.resource?.items
  const state = listState(read, items?.length ?? 0, { laterPage: page > 1 })
  const canPlan = canManage && previewActivityAllowed(source, 'Removal')
  const task = (...query: Parameters<typeof taskQuery>) =>
    navigation.href('gitops', source.id, 'plans', newPlan) + taskQuery(...query)
  return (
    <section aria-label="Resources">
      {canPlan && (
        <div className="row-actions gitops-section-actions">
          <a className="button" href={task('adopt')}>
            Adopt existing resources
          </a>
        </div>
      )}
      <ResourceList
        kind={resources}
        state={state}
        read={read}
        items={items}
        onFirstPage={() => setPage(1)}
        plain
        table={{
          label: 'Resources of this source',
          itemKey: (item) => `${item.kind}/${item.resourceId}`,
          rowTestId: (item) => `gitops-resource-${item.resourceId}`,
          columns: [
            {
              id: 'resource',
              label: 'Resource',
              render: (item) => (
                <ResourceName resource={item} resourceTypeId={item.resourceTypeId} />
              ),
            },
            {
              id: 'state',
              label: 'State',
              render: (item) => (
                <>
                  <State words={resourceWords(item)} />
                  {item.blocker && (
                    <p>
                      <code>{safeCode(item.blocker)}</code>
                    </p>
                  )}
                </>
              ),
            },
            {
              id: 'run',
              label: 'Last run',
              render: ({ lastRunId }) =>
                lastRunId ? (
                  <a href={navigation.href('gitops', source.id, 'runs', lastRunId)}>Open run</a>
                ) : (
                  '—'
                ),
            },
            ...(canPlan
              ? [
                  {
                    id: 'actions',
                    label: 'Change',
                    render: (item: NonNullable<typeof items>[number]) =>
                      item.pendingRemoval ? (
                        <a href={task('remove', item)}>Remove…</a>
                      ) : (
                        <a href={task('replace', item)}>Rename or replace…</a>
                      ),
                  },
                ]
              : []),
          ],
        }}
      />
      {(page > 1 || read.resource?.hasMore) && (
        <PageControls label="resources" page={page} value={read.resource} onPage={setPage} />
      )}
    </section>
  )
}
