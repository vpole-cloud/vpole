// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { Disclosure } from '../../ui/Disclosure'
import { BranchIcon, LayersIcon } from '../../ui/icons'
import { RelativeTime } from '../../ui/RelativeTime'
import { CommitLink, State } from './parts'
import { RunDiagnostics } from './RunDiagnostics'
import { RetryAction } from './SourceActions'
import {
  directoryName,
  intervalText,
  appliedCommitLinked,
  operationSummary,
  pruneWords,
  repositoryName,
  resourceCount,
  runWords,
  sourceSentence,
  triggerText,
} from './texts'
import type { GitOpsSource } from './types'

/** The overview: which commit the branch has, which one vPole has, and what the last run did. */
export function SourceState({
  source,
  unknown,
  onRetry,
}: {
  source: GitOpsSource
  /** The last read failed, so nothing here is claimed about now. */
  unknown: boolean
  onRetry?: () => void
}) {
  const { navigation } = useAppServices()
  const [technical, setTechnical] = useState(false)
  const { repository, synchronization, latestRun, inventory } = source
  const { observedCommit, fullyAppliedCommit } = synchronization
  const same = !unknown && observedCommit !== null && observedCommit === fullyAppliedCommit
  const section = (id: string, item?: string) => navigation.href('gitops', source.id, id, item)
  return (
    <div className="page-columns">
      <div className="gitops-column">
        <section className="panel" aria-label="Branch and vPole">
          <h2 className="panel__title">
            {unknown
              ? 'The state now is unknown. This is the last answer.'
              : sourceSentence(source)}
          </h2>
          {source.activity !== 'Detached' && (
            <div className={`commit-track${same ? ' commit-track--same' : ''}`}>
              <div className="commit-track__end">
                <BranchIcon />
                <div>
                  <span className="field__hint">Last seen on {repository.branch}</span>
                  {observedCommit ? (
                    <CommitLink commit={observedCommit} repository={repository} />
                  ) : (
                    <strong>Not read yet</strong>
                  )}
                </div>
              </div>
              <span className="commit-track__line" aria-hidden="true" />
              <div className="commit-track__end">
                <LayersIcon />
                <div>
                  <span className="field__hint">Applied in vPole</span>
                  {fullyAppliedCommit ? (
                    <CommitLink
                      commit={fullyAppliedCommit}
                      repository={repository}
                      linked={appliedCommitLinked(source)}
                    />
                  ) : (
                    <strong>None yet</strong>
                  )}
                </div>
              </div>
            </div>
          )}
          {same && source.activity === 'Active' && (
            <p className="field__hint">
              This is about the configuration. Whether a resource runs is on its own page.
            </p>
          )}
        </section>
        {latestRun && (
          <section className="panel" aria-label="Last run">
            <div className="panel__header">
              <h2 className="panel__title">Last run</h2>
              <a href={section('runs')}>All runs</a>
            </div>
            <p className="name-with-status">
              <a href={section('runs', latestRun.id)}>
                {operationSummary(latestRun) ?? 'Open this run'}
              </a>
              <State words={runWords[latestRun.status]} />
            </p>
            <p className="field__hint">
              {triggerText(latestRun.trigger)} · <RelativeTime at={latestRun.createdAtUtc} />
            </p>
            {/* The notice above the sections already asks for the approval. */}
            {latestRun.status !== 'AwaitingConfirmation' && (
              <RunDiagnostics run={latestRun} activity={source.activity} />
            )}
            <div className="gitops-form-actions">
              <RetryAction source={source} run={latestRun} onRetry={onRetry} />
            </div>
          </section>
        )}
      </div>
      <div className="gitops-column">
        <section className="panel" aria-label="Source">
          <div className="panel__header">
            <h2 className="panel__title">
              {source.activity === 'Detached' ? 'What vPole read' : 'What vPole reads'}
            </h2>
            <a href={section('settings')}>Settings</a>
          </div>
          <dl className="create-summary">
            <div>
              <dt>Repository</dt>
              <dd>
                {/^https:\/\//.test(repository.displayUrl) ? (
                  <a href={repository.displayUrl} target="_blank" rel="noreferrer">
                    {repositoryName(repository)}
                  </a>
                ) : (
                  repositoryName(repository)
                )}
              </dd>
            </div>
            <div>
              <dt>Branch and directory</dt>
              <dd>
                {repository.branch} · {directoryName(repository)}
              </dd>
            </div>
            <div>
              <dt>Checks the branch</dt>
              <dd>
                {source.activity === 'Active'
                  ? `After each push and ${intervalText(source.pollIntervalSeconds)}`
                  : 'Not now'}
              </dd>
            </div>
            <div>
              <dt>Resources removed from Git</dt>
              <dd>
                {pruneWords[source.prune].title} ({pruneWords[source.prune].detail})
              </dd>
            </div>
            <div>
              <dt>Manages</dt>
              <dd>
                <a href={section('resources')}>
                  {inventory.owned ? resourceCount(inventory.owned) : 'No resources'}
                </a>
              </dd>
            </div>
          </dl>
        </section>
        <Disclosure title="Technical details" open={technical} onToggle={setTechnical}>
          <dl className="create-summary">
            {(
              [
                ['Source ID', source.id],
                ['Resource type', gitOpsSourceResourceType],
                ['Commit seen on the branch', observedCommit],
                ['Commit accepted by a run', synchronization.attemptedCommit],
                ['Commit fully applied', fullyAppliedCommit],
                [
                  'Generation, requested and completed',
                  `${synchronization.requestedGeneration} / ${synchronization.completedGeneration}`,
                ],
                ['Source revision', source.revision],
                ['Inventory revision', inventory.revision],
              ] as const
            ).map(([label, value]) => (
              <div key={label}>
                <dt>{label}</dt>
                <dd>
                  <code>{value ?? '—'}</code>
                </dd>
              </div>
            ))}
          </dl>
        </Disclosure>
      </div>
    </div>
  )
}
