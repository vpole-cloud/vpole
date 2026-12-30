// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState } from 'react'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { UsedResources } from '../../ui/UsedResources'
import { RecentChanges } from '../audit/RecentChanges'
import { resourceConnectionPermissions } from '../operations/permissions'
import { fetchFunctionRuns, fetchFunctionUsage } from './api'
import { AttemptsChart } from './AttemptsChart'
import { Handlers } from './Handlers'
import { firstHour, servingRelease, usageByHandler, usageByHour } from './model'
import { functionType } from './pages'
import { functionPermissions } from './permissions'
import { ReleaseFacts } from './ReleaseFacts'
import { RunNow } from './RunNow'
import { isUnfinished, runResult } from './runModel'
import { runInTheWay } from './startModel'
import type { FunctionDetails, FunctionRelease, FunctionRun, TimerTrigger } from './types'
import { useRefreshOn } from './useRefreshOn'
import { useRunStarters } from './useRunStarters'
import './functions.css'

/** What the function answers to, how it did in the last day and what runs. Each part reads and fails alone. */
export function FunctionOverview({
  details,
  releases,
  onRefresh,
}: {
  details: FunctionDetails
  releases: ReturnType<typeof useScopedQuery<FunctionRelease[]>>
  /** Reads the function again. */
  onRefresh: () => Promise<unknown>
}) {
  const { api, tenant, navigation } = useAppServices()
  const { credential, invalidate } = useProviderInvalidation(api)
  const { functionApp, activeRevision, pendingRevision, publicUrl } = details
  const { id, resourceGroupId } = functionApp
  const from = firstHour(useNow())
  const usage = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'usage', id],
    interval: 60000,
    resourceGroupId,
    load: (signal) =>
      fetchFunctionUsage(
        api.baseUrl,
        id,
        new Date(from).toISOString(),
        credential(),
        api.tenantId,
        signal,
      ),
  })
  useRefreshOn(from, usage.refreshAfterWrite)
  const buckets = usage.resource?.buckets
  const live = servingRelease(details)
  const shown = activeRevision ?? pendingRevision ?? releases.resource?.[0]
  const hasTimer = shown?.spec.handlers.some(({ trigger }) => trigger.type === 'timer')
  const mayStart =
    functionApp.status !== 'Deleting' && tenant.can(functionPermissions.write, { resourceGroupId })
  const mayReadRuns = tenant.can(functionPermissions.logsRead, { resourceGroupId })
  // The same read as in the section Runs. It tells which timer is still busy.
  const runs = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'runs', id, false],
    interval: 20000,
    enabled: Boolean(hasTimer && mayStart && mayReadRuns),
    resourceGroupId,
    load: (signal) => fetchFunctionRuns(api.baseUrl, id, false, credential(), api.tenantId, signal),
  })
  const items = runs.resource ?? []
  useVisibleRefresh(items.some(isUnfinished), runs.refresh, 5000)
  const starter = useRunStarters(items)
  const [accepted, setAccepted] = useState<{ id: string; handler: string }>()
  const [refused, setRefused] = useState<{ handler: string; answerLost: boolean }>()
  // An open question goes together with its handler, so what happened stays here.
  const refusedAndGone =
    refused &&
    shown &&
    !shown.spec.handlers.some(
      ({ name, trigger }) => name === refused.handler && trigger.type === 'timer',
    )
      ? refused
      : undefined
  const place = useRef<HTMLElement>(null)
  const isGone = Boolean(refusedAndGone)
  useEffect(() => {
    // The question took the focus with it, and the next Tab would start at the top of the page.
    if (isGone && document.activeElement === document.body) place.current?.focus()
  }, [isGone])
  const startedRun = items.find((run) => run.id === accepted?.id)
  const blockedBy = (trigger: TimerTrigger) => {
    const run = runInTheWay(trigger, items)
    if (!run) return undefined
    return run.startedBy
      ? `The run that ${starter(run)} started has not ended.`
      : 'A run has not ended, and this timer allows one at a time.'
  }
  // Without any release there are no secrets; without an answer nobody knows.
  const secrets =
    shown || releases.resource
      ? Object.values(shown?.spec.configuration.secretReferences ?? {})
      : undefined
  return (
    <>
      <section className="panel" aria-label="Handlers" ref={place} tabIndex={-1}>
        <div className="panel__header">
          <h2 className="panel__title">Handlers</h2>
          {buckets && <span className="field__hint function-note">Last 24 hours</span>}
        </div>
        {!shown && (
          <p className="field__hint">
            {releases.resource
              ? 'This function has no release yet.'
              : releases.failure
                ? 'The handlers are not known, because the releases could not be read.'
                : 'Loading handlers…'}
          </p>
        )}
        {refusedAndGone && (
          <Notice tone="error">
            {refusedAndGone.answerLost
              ? `vPole did not answer, so the run of ${refusedAndGone.handler} may have started.`
              : `${refusedAndGone.handler} was not started.`}{' '}
            The function does not have this timer any more.
          </Notice>
        )}
        {accepted && (
          <Notice>
            {startedRun && !isUnfinished(startedRun)
              ? `The run of ${accepted.handler} has ended: ${resultText(startedRun)}.`
              : `vPole accepted the run of ${accepted.handler}.`}{' '}
            {mayReadRuns && <a href={navigation.href('functions', id, 'runs')}>Show the runs</a>}
          </Notice>
        )}
        {shown && (
          <Handlers
            release={shown}
            live={shown === live}
            functionRoute={functionApp.functionRoute}
            publicUrl={publicUrl}
            usage={buckets && usageByHandler(buckets, from)}
            timerAction={
              mayStart && hasTimer
                ? (handler, trigger) => (
                    <RunNow
                      app={functionApp}
                      handler={handler}
                      trigger={trigger}
                      release={live?.revisionNumber}
                      blocked={blockedBy(trigger)}
                      onAccepted={async (runId) => {
                        setRefused(undefined)
                        setAccepted({ id: runId, handler })
                        await Promise.all([
                          runs.refreshAfterWrite(),
                          invalidate([['audit-records']]),
                        ])
                      }}
                      onClose={() => setRefused(undefined)}
                      onRefused={(answerLost) => {
                        setRefused({ handler, answerLost })
                        return Promise.all([runs.refreshAfterWrite(), onRefresh()])
                      }}
                    />
                  )
                : undefined
            }
          />
        )}
      </section>
      <section className="panel" aria-label="Attempts by hour">
        {usage.failure && (
          <Notice tone="error">
            The counts could not be read. {usage.failure}{' '}
            {buckets && 'The counts shown may be out of date. '}
            <Button onClick={() => void usage.refresh()}>Try again</Button>
          </Notice>
        )}
        {buckets ? (
          <AttemptsChart hours={usageByHour(buckets, from)} />
        ) : (
          <>
            <h2 className="panel__title">Attempts by hour</h2>
            {!usage.failure && <p className="field__hint">Loading counts…</p>}
          </>
        )}
      </section>
      <div className="page-columns page-columns--even">
        <LiveRelease release={live} />
        {tenant.can(resourceConnectionPermissions.read, { resourceGroupId }) && (
          <UsedResources
            resourceType={functionType}
            resourceId={id}
            resourceGroupId={resourceGroupId}
            secretIds={secrets?.map(({ secretId }) => secretId)}
            nothing="This function uses no other resource."
            action={<a href={navigation.href('functions', id, 'connections')}>All connections</a>}
          />
        )}
      </div>
      <RecentChanges
        resourceType={functionType}
        resourceId={id}
        resourceGroupId={resourceGroupId}
        allHref={navigation.href('functions', id, 'activity')}
      />
    </>
  )
}

const resultText = (run: FunctionRun) => {
  const { label, detail } = runResult(run)
  return [label.toLowerCase(), detail].filter(Boolean).join(' ')
}

function LiveRelease({ release }: { release: FunctionRelease | null }) {
  if (!release)
    return (
      <section className="panel" aria-label="Live release">
        <h2 className="panel__title">Live release</h2>
        <p className="field__hint">No release is live, so nothing starts the handlers.</p>
      </section>
    )
  return (
    <section className="panel" aria-label="Live release">
      <h2 className="panel__title">Live release</h2>
      <ReleaseFacts release={release} />
    </section>
  )
}
