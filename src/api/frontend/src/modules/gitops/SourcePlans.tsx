// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { Notice } from '../../ui/components'
import { listState, type ListKind } from '../../ui/listState'
import { RelativeTime } from '../../ui/RelativeTime'
import { ResourceList } from '../../ui/ResourceList'
import { fetchPreviews } from './api'
import { sourceInterval } from './model'
import { PageControls } from './PageControls'
import { newPlan, planTasks, taskQuery } from './pages'
import { CommitLink, State } from './parts'
import { previewActivityAllowed } from './previewModel'
import { planReadsSource, planSummary, planWordsOf } from './texts'
import type { GitOpsSource } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'
import { usePageNumber } from './usePageNumber'

const plans = {
  one: 'plan',
  many: 'plans',
  purpose:
    'A plan lists every change before it happens. Nothing changes until somebody approves it.',
} satisfies ListKind

export function SourcePlans({
  source,
  canManage,
  draftHref,
}: {
  source: GitOpsSource
  canManage: boolean
  /** The form that the person started and left. */
  draftHref?: string
}) {
  const { navigation } = useAppServices()
  const [page, setPage] = usePageNumber()
  const read = useGitOpsQuery(
    ['previews', source.id, page],
    true,
    sourceInterval(source),
    (api, signal) => fetchPreviews(api, { sourceId: source.id, page }, signal),
  )
  const state = listState(read, read.resource?.items.length ?? 0, { laterPage: page > 1 })
  return (
    <>
      {canManage && draftHref && (
        <Notice>
          You started a plan and did not finish it. <a href={draftHref}>Continue</a>
        </Notice>
      )}
      {canManage && <PlanTasks source={source} />}
      <section aria-label="Plans">
        <ResourceList
          kind={plans}
          state={state}
          read={read}
          items={read.resource?.items}
          onFirstPage={() => setPage(1)}
          plain
          table={{
            label: 'Plans',
            itemKey: (plan) => plan.id,
            rowTestId: (plan) => `gitops-plan-${plan.id}`,
            columns: [
              {
                id: 'plan',
                label: 'Plan',
                render: (plan) => (
                  <span className="name-with-status">
                    <a href={navigation.href('gitops', source.id, 'plans', plan.id)}>
                      {planTasks.find(({ intent }) => intent === plan.intent)?.title ?? plan.intent}
                    </a>
                    <State words={planWordsOf(plan, source)} />
                  </span>
                ),
              },
              { id: 'changes', label: 'Changes', render: planSummary },
              {
                id: 'commit',
                label: 'Commit',
                render: (plan) =>
                  plan.commit ? (
                    <CommitLink
                      commit={plan.commit}
                      repository={source.repository}
                      linked={planReadsSource(plan, source)}
                    />
                  ) : (
                    '—'
                  ),
              },
              {
                id: 'created',
                label: 'Created',
                render: (plan) => <RelativeTime at={plan.createdAtUtc} />,
              },
            ],
          }}
        />
        {(page > 1 || read.resource?.hasMore) && (
          <PageControls label="plans" page={page} value={read.resource} onPage={setPage} />
        )}
      </section>
    </>
  )
}

/** The changes that a push alone cannot make. Each one opens a form that ends in a plan. */
export function PlanTasks({ source }: { source: GitOpsSource }) {
  const { navigation } = useAppServices()
  const tasks = planTasks.filter(({ intent }) => previewActivityAllowed(source, intent))
  if (!tasks.length) return null
  return (
    <section className="panel" aria-label="Plan a change">
      <h2 className="panel__title">Plan a change</h2>
      <p className="field__hint">
        You see every step before anything happens, and approve it or leave it.
      </p>
      <ul className="gitops-tasks">
        {tasks.map(({ id, title, description }) => (
          <li key={id}>
            <a href={navigation.href('gitops', source.id, 'plans', newPlan) + taskQuery(id)}>
              {title}
            </a>
            <p className="field__hint">{description}</p>
          </li>
        ))}
      </ul>
    </section>
  )
}
