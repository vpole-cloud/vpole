// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, EmptyState, Notice, StatusBadge } from '../../ui/components'
import { listState, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { fetchFunctionRuns, mostRuns, retryFunctionRun } from './api'
import { scheduleText } from './cronText'
import { functionPermissions } from './permissions'
import { FailureMessage } from './ReleaseProblem'
import {
  isRetriedFailure,
  isUnfinished,
  retryRefusal,
  runMessage,
  runResult,
  timerOf,
} from './runModel'
import { plannedAt } from './times'
import type { FunctionApp, FunctionRelease, FunctionRun } from './types'
import { useRunStarters } from './useRunStarters'
import './functions.css'

const runs: ListKind = {
  one: 'run',
  many: 'runs',
  purpose: 'Every run of a timer appears here with its result.',
}
const filterName = 'failedOnly'

/** The runs of the timers of a function. The filter lives in the address. */
export function FunctionRuns(props: {
  app: FunctionApp
  releases: readonly FunctionRelease[] | null
  /** Reads the function again. */
  onRefresh: () => Promise<unknown>
}) {
  const { tenant } = useAppServices()
  const { resourceGroupId } = props.app
  // While access is unknown the API decides.
  if (!tenant.accessUnknown && !tenant.can(functionPermissions.logsRead, { resourceGroupId }))
    return (
      <EmptyState title="Your access does not include the runs">
        <p>
          A run can show messages of the code, so it needs the permission{' '}
          <code>{functionPermissions.logsRead.id}</code>. Overview shows how many runs there were.
        </p>
      </EmptyState>
    )
  return <Runs {...props} />
}

function Runs({ app, releases, onRefresh }: Parameters<typeof FunctionRuns>[0]) {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { id, resourceGroupId } = app
  const failedOnly = new URLSearchParams(navigation.search).get(filterName) === 'true'
  const section = useRef<HTMLElement>(null)
  const [asked, setAsked] = useState<FunctionRun>()
  /** The run as it was when its retry was accepted. */
  const [retried, setRetried] = useState<FunctionRun>()
  const wasAsked = useRef(false)
  useEffect(() => {
    // A closed question gives the focus back to its button, which can be gone after a retry or a refusal.
    if (wasAsked.current && !asked && document.activeElement === document.body)
      section.current?.focus()
    wasAsked.current = Boolean(asked)
  }, [asked])
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'runs', id, failedOnly],
    interval: 20000,
    resourceGroupId,
    load: (signal) =>
      fetchFunctionRuns(api.baseUrl, id, failedOnly, credential(), api.tenantId, signal),
  })
  const items = read.resource ?? []
  const starter = useRunStarters(items)
  useVisibleRefresh(items.some(isUnfinished), read.refresh, 5000)
  const mayRetry =
    app.status !== 'Deleting' && tenant.can(functionPermissions.write, { resourceGroupId })
  const filter = (value: boolean) =>
    navigation.setSearch(new URLSearchParams(value ? { [filterName]: 'true' } : {}))
  const state = listState(read, items.length, { filtered: failedOnly })
  const again = items.find(({ id }) => id === retried?.id)
  const endedAgain = again && !isUnfinished(again) && !isRetriedFailure(again, retried)
  const shown = releases?.find((release) => release.id === app.activeRevisionId) ?? releases?.[0]
  const noTimer =
    shown && !shown.spec.handlers.some(({ trigger }) => trigger.type === 'timer')
      ? `Release ${shown.revisionNumber} has no timer, and only a timer makes runs.`
      : undefined
  return (
    <section className="function-runs" aria-label="Runs" ref={section} tabIndex={-1}>
      <div className="function-runs__filter">
        <label className="toggle-row">
          <input
            type="checkbox"
            checked={failedOnly}
            onChange={({ target }) => filter(target.checked)}
          />
          Failed only
        </label>
        <p className="field__hint function-note">
          {failedOnly
            ? 'Runs whose last attempt failed. A run that is retried leaves this list.'
            : 'Only runs of timers. Calls over HTTP are counted on Overview.'}
        </p>
      </div>
      {retried && !endedAgain && (
        <Notice>
          vPole accepted the retry of the run of {retried.handlerName}{' '}
          {retried.startedBy ? 'started by hand on' : 'planned for'} {plannedTime(retried)}.
          {failedOnly && ' It leaves this list, and comes back only if it fails again.'}
        </Notice>
      )}
      <ResourceList
        kind={noTimer ? { ...runs, purpose: noTimer } : runs}
        state={state}
        read={read}
        items={items}
        plain
        noMatch={noTimer ?? 'No run that vPole keeps has finally failed.'}
        onClearFilters={() => filter(false)}
        table={{
          label: 'Runs',
          itemKey: (run) => run.id,
          rowTestId: (run) => `run-${run.id}`,
          columns: [
            {
              id: 'handler',
              label: 'Handler',
              render: (run) => (
                <>
                  <strong className="function-text">{run.handlerName}</strong>
                  <FailureMessage>{runMessage(run) ?? ''}</FailureMessage>
                </>
              ),
            },
            {
              id: 'planned',
              label: 'Time',
              render: (run) => <Planned run={run} releases={releases} starter={starter(run)} />,
            },
            {
              id: 'result',
              label: 'Result',
              render: (run) => {
                const { label, tone, detail } = runResult(
                  run,
                  timerOf(run, releases)?.retry.maxAttempts,
                )
                return (
                  <>
                    <StatusBadge tone={tone}>{label}</StatusBadge>
                    {detail && <p className="field__hint function-note">{detail}</p>}
                    {run.state === 'Failed' &&
                      mayRetry &&
                      !isRetriedFailure(run, retried) &&
                      (run.revisionId === app.activeRevisionId ? (
                        <Button onClick={() => setAsked(run)}>Retry run</Button>
                      ) : (
                        <p className="field__hint function-note">
                          {releaseName(run, releases)} is not live, so this run cannot be retried.
                        </p>
                      ))}
                  </>
                )
              },
            },
          ],
        }}
      />
      {(state === 'rows' || (!noTimer && ['no-match', 'nothing'].includes(state))) && (
        <p className="field__hint function-note">
          vPole keeps a finished run for 7 days and then removes it. The list has the newest{' '}
          {mostRuns} at most, with times in your time zone.
        </p>
      )}
      {asked && (
        <RetryQuestion
          key={asked.id}
          app={app}
          run={asked}
          onClose={() => setAsked(undefined)}
          onRefused={() => Promise.all([read.refreshAfterWrite(), onRefresh()])}
          onAccepted={async () => {
            setRetried(asked)
            setAsked(undefined)
            await read.refreshAfterWrite()
          }}
        />
      )}
    </section>
  )
}

const plannedTime = ({ scheduledForUtc }: FunctionRun) =>
  plannedAt.format(Date.parse(scheduledForUtc))

const releaseName = (run: FunctionRun, releases: readonly FunctionRelease[] | null) => {
  const release = releases?.find(({ id }) => id === run.revisionId)
  return release ? `Release ${release.revisionNumber}` : 'Its release'
}

function Planned({
  run,
  releases,
  starter,
}: {
  run: FunctionRun
  releases: readonly FunctionRelease[] | null
  /** Who started it by hand. */
  starter?: string
}) {
  const timer = timerOf(run, releases)
  const missed = run.missedOccurrenceCount
  return (
    <>
      <time dateTime={run.scheduledForUtc}>{plannedTime(run)}</time>
      {starter ? (
        <p className="field__hint function-note function-text">Run now by {starter}</p>
      ) : (
        timer && (
          <p className="field__hint function-note">{scheduleText(timer.cron, timer.timeZone)}</p>
        )
      )}
      {missed > 0 && (
        <p className="field__hint function-note">
          {missed} planned {missed === 1 ? 'time' : 'times'} passed without a run.
        </p>
      )}
    </>
  )
}

function RetryQuestion({
  app,
  run,
  onClose,
  onRefused,
  onAccepted,
}: {
  app: FunctionApp
  run: FunctionRun
  onClose: () => void
  onRefused: () => Promise<unknown>
  onAccepted: () => Promise<void>
}) {
  const { api } = useAppServices()
  const { credential, identity } = useApiScope(api)
  const mutation = useScopedMutation(`${identity}:${run.id}`)
  const refusal = retryRefusal(mutation.error)
  return (
    <ConfirmationDialog
      title={`Retry this run of ${run.handlerName}?`}
      confirmLabel="Retry run"
      confirmVariant="primary"
      busy={mutation.busy}
      confirmDisabled={refusal?.final}
      failure={refusal?.text}
      onCancel={onClose}
      onConfirm={() =>
        void mutation
          .run(
            (signal) =>
              retryFunctionRun(api.baseUrl, app.id, run.id, credential(), api.tenantId, signal),
            onAccepted,
          )
          .catch(onRefused)
      }
    >
      <p>
        The handler runs again for {plannedTime(run)}. What the failed{' '}
        {run.attemptNumber === 1 ? 'attempt' : 'attempts'} already did can happen a second time.
      </p>
    </ConfirmationDialog>
  )
}
