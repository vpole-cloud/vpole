// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, DataTable, EmptyState, Notice } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { RelativeTime } from '../../ui/RelativeTime'
import { fetchOperations, fetchRun } from './api'
import { phaseLabel, runExecuting, safeCode } from './model'
import { PageControls } from './PageControls'
import { CommitLink, ResourceName, State } from './parts'
import { kindResourceType } from './resourceKinds'
import { RunDiagnostics } from './RunDiagnostics'
import { RetryAction } from './SourceActions'
import { operationSummary, resourceChanges, runWords, triggerText } from './texts'
import type { GitOpsRun, GitOpsSource } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'
import { usePageNumber } from './usePageNumber'

/** One run: what started it, what it changed and why it stopped. */
export function RunPage({
  source,
  runId,
  onRetry,
}: {
  source: GitOpsSource
  runId: string
  onRetry?: () => void
}) {
  const { navigation } = useAppServices()
  const [page, setPage] = usePageNumber()
  const [technical, setTechnical] = useState(false)
  const read = useGitOpsQuery<GitOpsRun>(
    ['run', source.id, runId],
    true,
    (value) => (runExecuting(value) ? 5000 : false),
    (api, signal) => fetchRun(api, { sourceId: source.id, runId }, signal),
  )
  const run = read.resource
  const operations = useGitOpsQuery(
    // The status is part of the key: a run can finish after the last read of its resources.
    ['operations', source.id, runId, page, run?.status ?? null],
    run !== null,
    runExecuting(run) ? 5000 : false,
    (api, signal) => fetchOperations(api, { sourceId: source.id, runId, page }, signal),
  )
  const section = (id: string, item?: string) => navigation.href('gitops', source.id, id, item)
  if (!run)
    return (
      <EmptyState
        title={
          read.errorStatus === 404
            ? 'This run was not found.'
            : read.failure
              ? 'This run could not be loaded.'
              : 'Loading run…'
        }
        error={Boolean(read.failure)}
      >
        <a href={section('runs')}>All runs</a>
        {read.failure && read.errorStatus !== 404 && (
          <Button onClick={() => void read.refresh()}>Try again</Button>
        )}
      </EmptyState>
    )
  const steps = operations.resource?.items ?? []
  const items = resourceChanges(steps, run)
  return (
    <>
      <section className="panel" aria-label="Run">
        <p className="gitops-back">
          <a href={section('runs')}>All runs</a>
        </p>
        <div className="panel__header">
          <div className="name-with-status">
            <h2 className="panel__title">
              {run.commit ? (
                <>
                  Run of commit{' '}
                  <CommitLink
                    commit={run.commit}
                    repository={source.repository}
                    linked={run.configurationRevision === source.revision}
                  />
                </>
              ) : (
                'Run of an approved plan'
              )}
            </h2>
            <State words={runWords[run.status]} />
          </div>
          <div className="row-actions">
            {run.lifecycle && (
              <a className="button" href={section('plans', run.lifecycle.previewId)}>
                Open its plan
              </a>
            )}
            <RetryAction source={source} run={run} onRetry={read.failure ? undefined : onRetry} />
          </div>
        </div>
        <p className="field__hint">
          {triggerText(run.trigger)} · <RelativeTime at={run.createdAtUtc} />
          {operationSummary(run) && ` · ${operationSummary(run)}`}
          {run.retryOfRunId && (
            <>
              {' · '}
              <a href={section('runs', run.retryOfRunId)}>Retry of an earlier run</a>
            </>
          )}
        </p>
        {read.failure && (
          <Notice tone="error">
            {read.failure} The last loaded data is shown.{' '}
            <Button onClick={() => void read.refresh()}>Try again</Button>
          </Notice>
        )}
        <RunDiagnostics run={run} activity={source.activity} />
      </section>
      <section className="panel" aria-label="Resources of this run">
        <h2 className="panel__title">Resources</h2>
        {operations.failure && (
          <Notice tone="error">
            {operations.failure}{' '}
            <Button onClick={() => void operations.refresh()}>Try again</Button>
          </Notice>
        )}
        {items.length > 0 ? (
          <DataTable
            label="Resources of this run"
            items={items}
            itemKey={({ resource }) => `${resource.kind}/${resource.resourceId}`}
            rowTestId={({ resource }) => `gitops-operation-${resource.resourceId}`}
            columns={[
              {
                id: 'resource',
                label: 'Resource',
                render: ({ resource, exists }) => (
                  <ResourceName
                    resource={resource}
                    resourceTypeId={exists ? kindResourceType(resource.kind) : null}
                  />
                ),
              },
              { id: 'action', label: 'Change', render: ({ name }) => name },
              {
                id: 'fields',
                label: 'Changed fields',
                render: ({ changedFields }) =>
                  changedFields.length ? <code>{changedFields.join(', ')}</code> : '—',
              },
              {
                id: 'state',
                label: 'State',
                render: ({ words, blocker }) => (
                  <>
                    {words ? <State words={words} /> : '—'}
                    {blocker && (
                      <p>
                        <code>{safeCode(blocker)}</code>
                      </p>
                    )}
                  </>
                ),
              },
            ]}
          />
        ) : (
          operations.resource && (
            <p className="field__hint">
              {runExecuting(run)
                ? 'vPole has not planned the changes yet.'
                : page > 1
                  ? 'This page has no resources.'
                  : runWords[run.status].tone === 'done'
                    ? 'This run had no resources to change.'
                    : 'This run stopped before it reached a resource.'}
            </p>
          )
        )}
        {(page > 1 || operations.resource?.hasMore) && (
          <PageControls
            label="resources"
            page={page}
            value={operations.resource}
            onPage={setPage}
          />
        )}
      </section>
      <Disclosure title="Technical details" open={technical} onToggle={setTechnical}>
        <dl className="web-service-facts">
          {(
            [
              ['Run ID', run.id],
              ['Commit', run.commit],
              ['Generation', run.generation],
              ['Source revision', run.configurationRevision],
              ['Requested by', run.requestedByUserId],
              ['Steps', [...new Set(steps.map((step) => phaseLabel(step.phase)))].join(', ')],
            ] as const
          ).map(([label, value]) => (
            <div key={label}>
              <dt>{label}</dt>
              <dd>
                <code>{value || '—'}</code>
              </dd>
            </div>
          ))}
        </dl>
      </Disclosure>
    </>
  )
}
