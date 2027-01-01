// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { ApiError } from '../../api/transport'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, EmptyState, Notice } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { RelativeTime } from '../../ui/RelativeTime'
import { confirmPreview, safeGitOpsError } from './api'
import { ErasureWait } from './ErasureWait'
import { newPlan, planTasks, taskQuery } from './pages'
import { CommitLink, State } from './parts'
import {
  approvalMatchesSource,
  dataLossActions,
  needsDataLossAcknowledgment,
  previewActivityAllowed,
  previewStamp,
  warningDescription,
} from './previewModel'
import { RepositoryTitle } from './RepositoryFields'
import { kindLabel } from './resourceKinds'
import {
  directoryName,
  outdatedPlan,
  planGroups,
  planReadsSource,
  planSummary,
  planWordsOf,
} from './texts'
import type { GitOpsPreview, GitOpsSource, PreviewAction } from './types'
import { useGitOpsMutation } from './useGitOpsQuery'
import { usePreviewReview } from './usePreviewReview'

/** One plan: every change it makes, and its approval. */
export function PlanPage({
  source,
  planId,
  canManage,
  healthy,
}: {
  source: GitOpsSource
  planId: string
  canManage: boolean
  /** The last read of the source succeeded. */
  healthy: boolean
}) {
  const { navigation } = useAppServices()
  const [technical, setTechnical] = useState(false)
  /** The plan as it was when the server said that it is out of date. */
  const [staleStamp, setStaleStamp] = useState<string | null>(null)
  const read = usePreviewReview(source.id, planId, true)
  const section = (id: string, item?: string) => navigation.href('gitops', source.id, id, item)
  if (!read.resource)
    return (
      <EmptyState
        title={
          read.errorStatus === 404
            ? 'This plan was not found.'
            : read.failure
              ? 'The whole plan could not be loaded.'
              : 'Loading plan…'
        }
        error={Boolean(read.failure)}
      >
        <a href={section('plans')}>All plans</a>
        {read.failure && read.errorStatus !== 404 && (
          <Button onClick={() => void read.refresh()}>Try again</Button>
        )}
      </EmptyState>
    )
  const { preview: plan, actions } = read.resource
  const task = planTasks.find(({ intent }) => intent === plan.intent)
  const open = plan.state === 'AwaitingConfirmation'
  const stamp = previewStamp(plan)
  const current = approvalMatchesSource(source, plan) && staleStamp !== stamp
  const taskHref =
    canManage && task && previewActivityAllowed(source, task.intent)
      ? section('plans', newPlan) + taskQuery(task.id)
      : undefined
  return (
    <>
      <div className="create-layout">
        <div className="create-layout__fields">
          <section className="panel" aria-label="Plan">
            <p className="gitops-back">
              <a href={section('plans')}>All plans</a>
            </p>
            <div className="name-with-status">
              <h2 className="panel__title">{task?.title ?? plan.intent}</h2>
              <State words={open && !current ? outdatedPlan : planWordsOf(plan, source)} />
            </div>
            {open && !current && (
              <Notice>
                Something changed after this plan was made, so it can no longer be approved.{' '}
                {taskHref && <a href={taskHref}>Make a new plan</a>}
              </Notice>
            )}
            {read.failure && (
              <Notice tone="error">
                {read.failure} The plan cannot be approved until it loads again.{' '}
                <Button onClick={() => void read.refresh()}>Try again</Button>
              </Notice>
            )}
          </section>
          {planGroups.map(({ action, title, description }) => {
            const items = actions.filter((item) => item.action === action)
            return (
              items.length > 0 && (
                <section key={action} className="panel" aria-label={title}>
                  <h2 className="panel__title">
                    {title} ({items.length})
                  </h2>
                  <p className="field__hint">{description}</p>
                  <PlannedChanges items={items} all={actions} />
                </section>
              )
            )
          })}
        </div>
        <Approval
          stamp={stamp}
          source={source}
          plan={plan}
          actions={actions}
          canManage={canManage}
          canApprove={
            canManage &&
            healthy &&
            open &&
            current &&
            hasHealthyCurrentQueryData(read) &&
            !read.failure &&
            previewActivityAllowed(source, plan.intent)
          }
          onStale={() => setStaleStamp(stamp)}
        />
      </div>
      <Disclosure title="Technical details" open={technical} onToggle={setTechnical}>
        <dl className="web-service-facts">
          {(
            [
              ['Plan ID and revision', `${plan.id} / ${plan.revision}`],
              ['Intent', plan.intent],
              ['Commit', plan.commit],
              ['Source revision', plan.sourceRevision],
              ['Inventory revision', plan.inventoryRevision],
              ['Desired hash', plan.input.kind === 'Repository' ? plan.input.desiredHash : null],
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
    </>
  )
}

const shownChanges = 20

function PlannedChanges({
  items,
  all,
}: {
  items: readonly PreviewAction[]
  all: readonly PreviewAction[]
}) {
  const [open, setOpen] = useState(false)
  return (
    <>
      <ul className="recent-changes">
        {(open ? items : items.slice(0, shownChanges)).map((item) => (
          <PlannedChange key={item.id} item={item} all={all} />
        ))}
      </ul>
      {!open && items.length > shownChanges && (
        <Button onClick={() => setOpen(true)}>Show all {items.length}</Button>
      )}
    </>
  )
}

function PlannedChange({ item, all }: { item: PreviewAction; all: readonly PreviewAction[] }) {
  const { resourceTypes } = useAppServices()
  const name = ({ kind, name }: { kind: string; name: string }) => (
    <>
      {kindLabel(kind, resourceTypes)} <strong>{name}</strong>
    </>
  )
  const before = item.dependencies.flatMap((id) => all.find((other) => other.id === id) ?? [])
  return (
    <li>
      <span>
        {name(item.resource)}
        {item.replacement && <> → {name(item.replacement)}</>}
      </span>
      {item.warnings.length > 0 && (
        <ul className="gitops-warnings">
          {item.warnings.map((code) => (
            <li key={code}>{warningDescription(code)}</li>
          ))}
        </ul>
      )}
      {item.changedFields.length > 0 ? (
        <p className="field__hint">
          Changed fields: <code>{item.changedFields.join(', ')}</code>
        </p>
      ) : (
        item.action === 'Adopt' && <p className="field__hint">Matches the manifest.</p>
      )}
      {before.length > 0 && (
        <p className="field__hint">
          After {before.map(({ resource }) => resource.name).join(', ')}
        </p>
      )}
    </li>
  )
}

const approvalTitles: Record<string, string> = {
  ResourceChanges: 'Apply this plan?',
  Adoption: 'Let Git take over these resources?',
  Removal: 'Delete these resources?',
  Replacement: 'Replace these resources?',
  Relocation: 'Move the source to this place?',
  Detach: 'Detach the resources from Git?',
}

/** So many resources are named before the approval; the page behind the dialog has all of them. */
const namedLosses = 5

function Approval({
  source,
  plan,
  stamp,
  actions,
  canManage,
  canApprove,
  onStale,
}: {
  source: GitOpsSource
  plan: GitOpsPreview
  stamp: string
  actions: readonly PreviewAction[]
  canManage: boolean
  /** The plan and its source are current, and this person may approve it. */
  canApprove: boolean
  onStale: () => void
}) {
  const { navigation, resourceTypes } = useAppServices()
  const mutation = useGitOpsMutation(`preview-confirm:${source.id}:${plan.id}`, canManage)
  const [asking, setAsking] = useState(false)
  const [understood, setUnderstood] = useState(false)
  const [acceptedRun, setAcceptedRun] = useState<string | null>(null)
  const [failure, setFailure] = useState<ApiError | null>(null)
  const [unknown, setUnknown] = useState(false)
  const close = () => {
    setAsking(false)
    setUnderstood(false)
  }
  // Another state of the plan is another decision: its dialog and its checkbox start again.
  const [previousStamp, setPreviousStamp] = useState(stamp)
  if (previousStamp !== stamp) {
    setPreviousStamp(stamp)
    setFailure(null)
    setUnknown(false)
    close()
  }
  const possible = canApprove && !acceptedRun
  // A plan that cannot be approved for a moment has to be looked at again.
  if (!possible && asking && !mutation.busy) close()
  const losesData = needsDataLossAcknowledgment(plan)
  const losses = dataLossActions(actions)
  const approve = async () => {
    if (!possible || (losesData && !understood)) return
    setFailure(null)
    try {
      await mutation.run(
        (api, signal) =>
          confirmPreview(
            api,
            { sourceId: source.id, previewId: plan.id, expectedRevision: plan.revision },
            signal,
          ),
        ({ runId }) => {
          setAcceptedRun(runId)
          setUnknown(false)
          close()
          navigation.openResource({
            resourceTypeId: gitOpsSourceResourceType,
            resourceId: source.id,
            section: 'runs',
            item: runId,
          })
        },
      )
    } catch (error) {
      if (error instanceof DOMException && error.name === 'AbortError') return
      const safe = safeGitOpsError(error)
      setFailure(safe)
      setUnknown(safe.status === 0 || safe.status >= 500)
      if (safe.code === 'gitops.preview-stale') {
        close()
        onStale()
      }
    }
  }
  const runId = acceptedRun ?? plan.runId
  const destroys = plan.summary.remove + plan.summary.replace > 0
  const input = plan.input.kind === 'Repository' ? plan.input.repository : null
  return (
    <section className="panel create-layout__summary" aria-label="Approval">
      <h2 className="panel__title">{possible ? 'Approve this plan' : 'About this plan'}</h2>
      <dl className="create-summary">
        <div>
          <dt>Changes</dt>
          <dd>{planSummary(plan)}</dd>
        </div>
        {plan.commit && (
          <div>
            <dt>Commit</dt>
            <dd>
              <CommitLink
                commit={plan.commit}
                repository={source.repository}
                linked={planReadsSource(plan, source)}
              />
            </dd>
          </div>
        )}
        {input && (
          <div>
            <dt>{plan.intent === 'Relocation' ? 'New place' : 'Read from'}</dt>
            <dd>
              {plan.intent === 'Relocation' && (
                <>
                  <RepositoryTitle location={input} /> ·{' '}
                </>
              )}
              {input.branch} · {directoryName(input)}
            </dd>
          </div>
        )}
        <div>
          <dt>Created</dt>
          <dd>
            <RelativeTime at={plan.createdAtUtc} />
          </dd>
        </div>
      </dl>
      {failure && !asking && <Notice tone="error">{failure.message}</Notice>}
      {possible && (
        <>
          <ErasureWait actions={actions} />
          <p className="field__hint">
            Nothing has changed yet. vPole checks the plan again when you approve it.
          </p>
          <div className="create-layout__actions">
            <Button
              variant={destroys ? 'danger' : 'primary'}
              onClick={() => {
                setFailure(null)
                setAsking(true)
              }}
            >
              Approve plan…
            </Button>
          </div>
        </>
      )}
      {runId && (
        <div className="create-layout__actions">
          <a className="button" href={navigation.href('gitops', source.id, 'runs', runId)}>
            Open its run
          </a>
        </div>
      )}
      {asking && possible && (
        <ConfirmationDialog
          title={approvalTitles[plan.intent] ?? 'Apply this plan?'}
          confirmLabel={unknown ? 'Repeat the same approval' : 'Approve and run'}
          confirmVariant={destroys ? 'danger' : 'primary'}
          busy={mutation.busy}
          confirmDisabled={losesData && !understood}
          onCancel={close}
          onConfirm={() => void approve()}
        >
          <p>{planSummary(plan)}. The run starts at once and cannot be undone here.</p>
          <ErasureWait actions={actions} />
          {losses.length > 0 && (
            <>
              <p>Data of these resources can be lost:</p>
              <ul>
                {losses.slice(0, namedLosses).map(({ id, resource }) => (
                  <li key={id}>
                    {kindLabel(resource.kind, resourceTypes)} <strong>{resource.name}</strong>
                  </li>
                ))}
                {losses.length > namedLosses && <li>and {losses.length - namedLosses} more</li>}
              </ul>
            </>
          )}
          {losesData && (
            <label className="toggle-row">
              <input
                type="checkbox"
                checked={understood}
                onChange={(event) => setUnderstood(event.target.checked)}
              />
              I understand that this can delete data for good.
            </label>
          )}
          {failure && <Notice tone="error">{failure.message}</Notice>}
          {unknown && (
            <Notice tone="warning">
              It is not known whether vPole received the approval. Repeating it is safe: the plan
              runs only once.
            </Notice>
          )}
        </ConfirmationDialog>
      )}
    </section>
  )
}
