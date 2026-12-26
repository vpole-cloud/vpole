// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import { approvalMatchesSource } from './previewModel'
import { runExecuting, sourceExecuting } from './model'
import type {
  GitOpsOperation,
  GitOpsPreview,
  GitOpsRun,
  GitOpsSource,
  LifecycleAction,
  RepositoryLocation,
  ResourceIdentity,
  RunStatus,
  SourceResource,
} from './types'

export interface StateWords {
  label: string
  tone: StatusTone
}

export const shortCommit = (commit: string) => commit.slice(0, 7)

/** "owner/repository" of the address, or the ID that the provider gave when there is no address. */
export function repositoryName({
  displayUrl,
  externalRepositoryId,
}: Pick<GitOpsSource['repository'], 'displayUrl' | 'externalRepositoryId'>) {
  const path = displayUrl.replace(/^https?:\/\/[^/]+\//, '').replace(/\.git$/, '')
  return path || externalRepositoryId
}
export const directoryName = ({
  manifestDirectory,
}: Pick<RepositoryLocation, 'manifestDirectory'>) => manifestDirectory || 'the whole repository'

/** All words for the state of a run. `done` says that vPole has the configuration, not that it runs. */
export const runWords: Record<RunStatus, StateWords> = {
  Queued: { label: 'Waiting to start', tone: 'info' },
  Resolving: { label: 'Reading the branch', tone: 'info' },
  Fetching: { label: 'Reading the manifests', tone: 'info' },
  Applying: { label: 'Applying', tone: 'info' },
  WaitingRetry: { label: 'Trying again', tone: 'warning' },
  PendingCleanup: { label: 'Removing resources', tone: 'info' },
  ConfigurationApplied: { label: 'Applied', tone: 'done' },
  AlreadyCurrent: { label: 'Nothing to change', tone: 'done' },
  LifecycleCompleted: { label: 'Plan applied', tone: 'done' },
  AwaitingConfirmation: { label: 'Needs approval', tone: 'warning' },
  Blocked: { label: 'Blocked', tone: 'danger' },
  Failed: { label: 'Failed', tone: 'danger' },
  Superseded: { label: 'Replaced by a newer run', tone: 'neutral' },
}

const triggers: Record<string, string> = {
  Manual: 'Started by a person',
  Webhook: 'Push to the branch',
  Poll: 'Regular check',
  Dependency: 'Another resource changed',
  Recovery: 'Continued by vPole',
}
export const triggerText = (trigger: string) => triggers[trigger] ?? trigger

/**
 * Whether the applied commit surely belongs to the repository that the source reads now. After a move the
 * API keeps the commit of the old one until the new one is applied.
 */
export const appliedCommitLinked = ({ synchronization }: GitOpsSource) =>
  synchronization.fullyAppliedCommit === synchronization.observedCommit

export const unknownState: StateWords = { label: 'State unknown', tone: 'neutral' }

/** The one state of a source beside its name. "Synced" is claimed only for the commit seen last. */
export function sourceWords(source: GitOpsSource): StateWords {
  const { activity, latestRun, synchronization } = source
  const stopped = latestRun && runWords[latestRun.status].tone === 'danger'
  if (activity === 'Detached' || activity === 'Deleted') return { label: activity, tone: 'neutral' }
  if (activity === 'Detaching')
    return stopped
      ? { label: 'Detaching stopped', tone: 'danger' }
      : { label: 'Detaching', tone: 'info' }
  if (activity === 'Paused') return { label: 'Paused', tone: 'neutral' }
  if (sourceExecuting(source))
    return latestRun?.status === 'WaitingRetry' || latestRun?.status === 'PendingCleanup'
      ? runWords[latestRun.status]
      : { label: 'Syncing', tone: 'info' }
  if (latestRun?.status === 'Failed') return { label: 'Sync failed', tone: 'danger' }
  if (latestRun?.status === 'Blocked' || latestRun?.status === 'AwaitingConfirmation')
    return runWords[latestRun.status]
  return synchronization.fullyAppliedCommit &&
    synchronization.fullyAppliedCommit === synchronization.observedCommit
    ? { label: 'Synced', tone: 'done' }
    : { label: 'Waiting for a sync', tone: 'neutral' }
}

const plural = (count: number, one: string, many = `${one}s`) =>
  `${count} ${count === 1 ? one : many}`
export const resourceCount = (count: number) => plural(count, 'resource')

/** What the state means for the resources, in one or two sentences. */
export function sourceSentence(source: GitOpsSource): string {
  const { observedCommit, fullyAppliedCommit } = source.synchronization
  const { branch } = source.repository
  const kept = fullyAppliedCommit
    ? `The resources keep the configuration of ${shortCommit(fullyAppliedCommit)}.`
    : 'No commit was fully applied yet.'
  const seen = observedCommit ? `commit ${shortCommit(observedCommit)}` : 'the latest commit'
  const { label } = sourceWords(source)
  switch (label) {
    case 'Synced':
      return `vPole has the configuration of the latest commit that it saw on ${branch}.`
    case 'Syncing':
      return `vPole is applying ${seen}.`
    case 'Trying again':
      return `Applying ${seen} did not work. vPole tries again by itself. ${kept}`
    case 'Removing resources':
      return 'vPole is waiting until the removed resources are gone. This can take days when their data has a retention time.'
    case 'Paused':
      return `vPole does not read ${branch}. Git still manages the resources. ${kept}`
    case 'Detaching':
      return 'vPole is giving the resources back to manual control.'
    case 'Detached':
      return 'Git no longer manages any resources here. They kept their configuration and are changed by hand.'
    case 'Needs approval':
      return `Applying ${seen} needs an approval. ${kept}`
    case 'Blocked':
    case 'Sync failed':
      return `${seen[0].toUpperCase() + seen.slice(1)} is not applied. ${kept}`
    default:
      return kept
  }
}

export function intervalText(seconds: number) {
  if (seconds % 3600 === 0) return seconds === 3600 ? 'every hour' : `every ${seconds / 3600} hours`
  if (seconds % 60 === 0) return seconds === 60 ? 'every minute' : `every ${seconds / 60} minutes`
  return `every ${seconds} seconds`
}

export const pruneWords = {
  Retain: { title: 'Keep them', detail: 'Retain' },
  Prune: { title: 'Remove them', detail: 'Prune' },
}

/** The run is over, and what it has not done stays undone. A run that needs an approval still waits. */
const runEnded = ({ status }: Pick<GitOpsRun, 'status'>) =>
  !runExecuting({ status }) && status !== 'AwaitingConfirmation'

const counted = (
  parts: readonly [number, string][],
  text: (count: number, word: string) => string,
) =>
  parts
    .filter(([count]) => count > 0)
    .map(([count, word]) => text(count, word))
    .join(', ')

/**
 * "1 created, 2 updated, 3 left"; null while nothing is known. The API counts creations and updates when
 * they are done, but the actions of a plan from the start, so those of an unfinished run are named as its plan.
 */
export function operationSummary(run: GitOpsRun): string | null {
  const { operations } = run
  if (!operations) return null
  const { lifecycle } = operations
  const finished = runWords[run.status].tone === 'done'
  const actions = (words: [adopt: string, replace: string, remove: string, detach: string]) =>
    [lifecycle?.adopt, lifecycle?.replace, lifecycle?.remove, lifecycle?.detach].map(
      (count, index): [number, string] => [count ?? 0, words[index]],
    )
  const done = counted(
    [
      [operations.create, 'created'],
      [operations.update, 'updated'],
      ...(finished ? actions(['adopted', 'replaced', 'removed', 'detached']) : []),
      [operations.noOp, 'unchanged'],
      [operations.blocked, 'blocked'],
      [operations.pending, runEnded(run) ? 'not reached' : 'left'],
    ],
    (count, word) => `${count} ${word}`,
  )
  const plan = finished
    ? ''
    : counted(
        actions(['adopt', 'replace', 'remove', 'detach']),
        (count, word) => `${word} ${count}`,
      )
  return [done, plan && `plan: ${plan}`].filter(Boolean).join('; ') || 'No resources'
}

const operationNames: Record<string, string> = {
  Create: 'Create',
  Update: 'Update',
  NoOp: 'No change',
  Blocked: 'Blocked',
  Adopt: 'Adopt',
  Replace: 'Replace',
  Remove: 'Remove',
  Detach: 'Detach',
  Retain: 'Keep',
  Apply: 'Create or update',
}
const operationName = ({ plan, lifecycle }: GitOpsOperation) =>
  operationNames[lifecycle?.action ?? plan?.action ?? ''] ?? '—'
const operationWords: Record<GitOpsOperation['status'], StateWords> = {
  Pending: { label: 'In progress', tone: 'info' },
  Succeeded: { label: 'Done', tone: 'done' },
  Blocked: { label: 'Blocked', tone: 'danger' },
  PendingCleanup: { label: 'Removing', tone: 'info' },
  AwaitingConfirmation: { label: 'Needs approval', tone: 'warning' },
}
const notReached: StateWords = { label: 'Not reached', tone: 'neutral' }

/** One row for each resource, whatever the number of steps that a run needed for it. */
interface ResourceChange {
  resource: ResourceIdentity
  name: string
  words: StateWords | null
  changedFields: string[]
  blocker: string | null
  /** False when the run removed it or has not made it. */
  exists: boolean
}
const urgency: GitOpsOperation['status'][] = [
  'Blocked',
  'AwaitingConfirmation',
  'PendingCleanup',
  'Pending',
  'Succeeded',
]
export function resourceChanges(
  operations: readonly GitOpsOperation[],
  run: Pick<GitOpsRun, 'status'>,
): ResourceChange[] {
  // The API keeps a step that never ran as pending, also after the run ended.
  const wordsOf = (status: GitOpsOperation['status']) =>
    runEnded(run) && (status === 'Pending' || status === 'AwaitingConfirmation')
      ? notReached
      : operationWords[status]
  const byResource = new Map<string, GitOpsOperation[]>()
  for (const item of operations) {
    const key = `${item.kind}/${item.resourceId}`
    byResource.set(key, [...(byResource.get(key) ?? []), item])
  }
  return [...byResource.values()].map((steps) => {
    const status = urgency.find((value) => steps.some((step) => step.status === value))!
    const change = steps.find(({ lifecycle }) => lifecycle) ?? steps.find(changes) ?? steps[0]
    return {
      resource: change,
      name: operationName(change),
      words: steps.some((step) => step.lifecycle || changes(step)) ? wordsOf(status) : null,
      changedFields: [
        ...new Set(
          steps.flatMap(
            ({ plan, lifecycle }) => lifecycle?.changedFields ?? plan?.changedFields ?? [],
          ),
        ),
      ],
      blocker: steps.find(({ blocker }) => blocker)?.blocker ?? null,
      exists:
        status === 'Succeeded' && !['Remove', 'Replace'].includes(change.lifecycle?.action ?? ''),
    }
  })
}
const changes = ({ plan }: GitOpsOperation) => plan?.action !== 'NoOp'

export function resourceWords(resource: SourceResource): StateWords {
  if (resource.blocker) return { label: 'Blocked', tone: 'danger' }
  if (resource.pendingRemoval) return { label: 'Removed from Git', tone: 'warning' }
  return resource.materialization === 'Allocated'
    ? { label: 'Not created yet', tone: 'info' }
    : { label: 'Declared in Git', tone: 'neutral' }
}

/** The groups of a plan, from what destroys to what changes nothing. */
export const planGroups: readonly {
  action: LifecycleAction
  title: string
  description: string
}[] = [
  { action: 'Remove', title: 'Will be deleted', description: 'vPole deletes these resources.' },
  {
    action: 'Replace',
    title: 'Will be replaced',
    description: 'vPole deletes each one and then creates the new one.',
  },
  {
    action: 'Adopt',
    title: 'Git takes over',
    description:
      'From now on their configuration comes from the branch. Fields that differ are changed, which can restart a resource.',
  },
  {
    action: 'Apply',
    title: 'Will be created or updated',
    description: 'They get the configuration of the branch.',
  },
  {
    action: 'Detach',
    title: 'Return to manual control',
    description: 'They keep running with the configuration that they have now.',
  },
  {
    action: 'Retain',
    title: 'Stay',
    description: 'Their manifests are gone, but they are kept and Git still manages them.',
  },
]

export const outdatedPlan: StateWords = { label: 'Out of date', tone: 'neutral' }

/** Whether the commit of a plan is one of the repository that the source reads now. */
export const planReadsSource = (plan: GitOpsPreview, source: GitOpsSource) =>
  plan.intent !== 'Relocation' && plan.sourceRevision === source.revision

export function planWordsOf(plan: GitOpsPreview, source: GitOpsSource): StateWords {
  if (plan.state === 'Confirmed') return { label: 'Approved', tone: 'done' }
  if (plan.state === 'PolicyAuthorized')
    return { label: 'Approved by the prune policy', tone: 'done' }
  if (!approvalMatchesSource(source, plan)) return outdatedPlan
  // Only a plan that the branch waits for is a problem; the others are offers that may be left.
  return source.latestRun?.status === 'AwaitingConfirmation' &&
    source.latestRun.lifecycle?.previewId === plan.id
    ? { label: 'Needs approval', tone: 'warning' }
    : { label: 'Not approved', tone: 'neutral' }
}

/** "Deletes 2, updates 1" for a list of plans. */
export function planSummary({ summary }: GitOpsPreview) {
  const parts: [number, string][] = [
    [summary.remove, 'deletes'],
    [summary.replace, 'replaces'],
    [summary.adopt, 'adopts'],
    [summary.apply, 'creates or updates'],
    [summary.detach, 'detaches'],
    [summary.retain, 'keeps'],
  ]
  const text = parts
    .filter(([count]) => count > 0)
    .map(([count, verb]) => `${verb} ${count}`)
    .join(', ')
  return text ? text[0].toUpperCase() + text.slice(1) : 'Changes no resources'
}
