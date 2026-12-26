// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { gitOpsRunFixture as run, gitOpsSourceFixture as source } from './testFixtures'
import {
  intervalText,
  operationSummary,
  repositoryName,
  resourceChanges,
  runWords,
  sourceWords,
} from './texts'
import type { GitOpsOperation, GitOpsSource, RunStatus, SourceActivity } from './types'

const commit = 'a'.repeat(40)
const at = (
  status: RunStatus,
  observedCommit: string | null = commit,
  activity: SourceActivity = 'Active',
): GitOpsSource => ({
  ...source,
  activity,
  latestRun: { ...run, status },
  synchronization: { ...source.synchronization, observedCommit, fullyAppliedCommit: commit },
})

describe('the state of a source', () => {
  it.each([
    [at('ConfigurationApplied'), 'Synced'],
    [at('AlreadyCurrent'), 'Synced'],
    // A newer commit was seen, or the source was never applied.
    [at('ConfigurationApplied', 'b'.repeat(40)), 'Waiting for a sync'],
    [{ ...source, latestRun: null }, 'Waiting for a sync'],
    [at('Applying'), 'Syncing'],
    [at('WaitingRetry'), 'Trying again'],
    [at('PendingCleanup'), 'Removing resources'],
    [at('Failed'), 'Sync failed'],
    [at('Blocked'), 'Blocked'],
    [at('AwaitingConfirmation'), 'Needs approval'],
    [at('ConfigurationApplied', commit, 'Paused'), 'Paused'],
    [at('Applying', commit, 'Detaching'), 'Detaching'],
    [at('Failed', commit, 'Detaching'), 'Detaching stopped'],
    [at('LifecycleCompleted', commit, 'Detached'), 'Detached'],
  ])('is one word for all its facts', (value, label) => {
    expect(sourceWords(value).label).toBe(label)
  })

  it('is green only when the latest commit is applied', () => {
    for (const status of Object.keys(runWords) as RunStatus[])
      if (sourceWords(at(status, 'b'.repeat(40))).tone === 'done')
        expect.unreachable(`${status} looks synced with an older commit`)
  })
})

describe('the resources of a run', () => {
  const step = (changes: Partial<GitOpsOperation>): GitOpsOperation => ({
    kind: 'WebService',
    name: 'web',
    resourceId: 'web',
    phase: 'Prepare',
    status: 'Succeeded',
    blocker: null,
    changed: true,
    plan: { action: 'Update', revision: 1, evaluatedAtUtc: '', changedFields: ['image'] },
    lifecycle: null,
    ...changes,
  })
  const unchanged = { action: 'NoOp', revision: 1, evaluatedAtUtc: '', changedFields: [] } as const

  it('joins the steps of one resource and shows the state that matters most', () => {
    const [change, ...others] = resourceChanges([
      step({ plan: { ...unchanged, changedFields: [] } }),
      step({ phase: 'Configure', status: 'Blocked', blocker: 'QuotaExceeded' }),
    ])
    expect(others).toEqual([])
    expect(change).toMatchObject({
      name: 'Update',
      words: { label: 'Blocked' },
      changedFields: ['image'],
      blocker: 'QuotaExceeded',
      exists: false,
    })
  })

  it('claims no work for a resource that stays as it is', () => {
    expect(resourceChanges([step({ plan: { ...unchanged, changedFields: [] } })])).toMatchObject([
      { name: 'No change', words: null, exists: true },
    ])
  })
})

it('counts what a run did, and what an unfinished one plans', () => {
  const operations = { create: 1, update: 2, noOp: 0, blocked: 0, lifecycle: null }
  const summary = (status: RunStatus) =>
    operationSummary({ ...run, status, operations } as typeof run)
  expect(summary('ConfigurationApplied')).toBe('1 created, 2 updated')
  expect(summary('Applying')).toBe('1 to create, 2 to update')
  expect(operationSummary(run)).toBeNull()
})

it('writes repositories and times as people do', () => {
  expect(repositoryName(source.repository)).toBe('org/repo')
  expect(repositoryName({ ...source.repository, displayUrl: '' })).toBe('repo')
  expect([60, 300, 3600, 7200, 90].map(intervalText)).toEqual([
    'every minute',
    'every 5 minutes',
    'every hour',
    'every 2 hours',
    'every 90 seconds',
  ])
})
