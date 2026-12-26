// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { listState, type ListKind } from '../../ui/listState'
import { RelativeTime } from '../../ui/RelativeTime'
import { ResourceList } from '../../ui/ResourceList'
import { fetchRuns } from './api'
import { sourceInterval } from './model'
import { PageControls } from './PageControls'
import { CommitLink, State } from './parts'
import { operationSummary, runWords, triggerText } from './texts'
import type { GitOpsSource } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'
import { usePageNumber } from './usePageNumber'

const runs = {
  one: 'run',
  many: 'runs',
  purpose: 'A run applies one commit or one approved plan.',
} satisfies ListKind

export function SourceRunList({ source }: { source: GitOpsSource }) {
  const { navigation } = useAppServices()
  const [page, setPage] = usePageNumber()
  const read = useGitOpsQuery(
    ['runs', source.id, page],
    true,
    sourceInterval(source),
    (api, signal) => fetchRuns(api, { sourceId: source.id, page }, signal),
  )
  const state = listState(read, read.resource?.items.length ?? 0, { laterPage: page > 1 })
  return (
    <section aria-label="Runs">
      <ResourceList
        kind={runs}
        state={state}
        read={read}
        items={read.resource?.items}
        onFirstPage={() => setPage(1)}
        plain
        table={{
          label: 'Runs',
          itemKey: (run) => run.id,
          rowTestId: (run) => `gitops-run-${run.id}`,
          columns: [
            {
              id: 'run',
              label: 'Run',
              render: (run) => (
                <>
                  <span className="name-with-status">
                    <a href={navigation.href('gitops', source.id, 'runs', run.id)}>
                      <RelativeTime at={run.createdAtUtc} />
                    </a>
                    <State words={runWords[run.status]} />
                  </span>
                  <p className="field__hint">{triggerText(run.trigger)}</p>
                </>
              ),
            },
            {
              id: 'commit',
              label: 'Commit',
              render: (run) =>
                run.commit ? (
                  <CommitLink
                    commit={run.commit}
                    repository={source.repository}
                    linked={run.configurationRevision === source.revision}
                  />
                ) : (
                  '—'
                ),
            },
            {
              id: 'changes',
              label: 'What it changed',
              render: (run) => operationSummary(run) ?? '—',
            },
          ],
        }}
      />
      {(page > 1 || read.resource?.hasMore) && (
        <PageControls label="runs" page={page} value={read.resource} onPage={setPage} />
      )}
    </section>
  )
}
