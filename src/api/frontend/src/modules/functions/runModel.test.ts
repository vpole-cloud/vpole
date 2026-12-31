// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { ApiError } from '../../api/transport'
import { retryRefusal, runMessage, runResult } from './runModel'
import { clockAt, duration } from './times'
import type { FunctionRun } from './types'

const at = '2026-12-29T03:00:00Z'
const run = (state: FunctionRun['state'], values: Partial<FunctionRun> = {}): FunctionRun => ({
  id: 'run',
  revisionId: 'release-4',
  triggerId: 'trigger',
  handlerName: 'report',
  scheduledForUtc: at,
  missedOccurrenceCount: 0,
  state,
  attemptNumber: 1,
  attemptStartedAtUtc: null,
  completedAtUtc: null,
  nextAttemptAtUtc: null,
  error: null,
  startedBy: null,
  ...values,
})
const failed = { code: 'timeout', message: 'No answer.', reason: null }

it.each([
  [run('Pending'), 'Waiting', ''],
  [run('Pending', { nextAttemptAtUtc: at, error: failed }), 'Waiting', `next at ${clockAt(at)}`],
  [run('Dispatching', { attemptNumber: 2 }), 'Starting', 'attempt 2'],
  [run('Running', { attemptStartedAtUtc: at }), 'Running', `since ${clockAt(at)}`],
  [
    run('RetryScheduled', { attemptNumber: 2, nextAttemptAtUtc: at, error: failed }),
    'Retrying',
    `attempt 2 of 3 failed, next at ${clockAt(at)}`,
  ],
  [
    run('Succeeded', { attemptStartedAtUtc: at, completedAtUtc: '2026-12-29T03:00:38Z' }),
    'Succeeded',
    'in 38 s',
  ],
  [run('Failed', { error: failed }), 'Failed', 'after 1 attempt'],
  [run('Failed', { attemptNumber: 3, error: failed }), 'Failed', 'after 3 attempts'],
])('says the state of a run in words', (value, label, detail) => {
  expect(runResult(value, 3)).toMatchObject({ label, detail })
})

it('does not count a fourth attempt out of three after a person retried the run', () => {
  const value = run('RetryScheduled', { attemptNumber: 4, nextAttemptAtUtc: at, error: failed })
  expect(runResult(value, 3).detail).toMatch(/^attempt 4 failed/)
})

it('tells a retry that a person asked for from an automatic one', () => {
  const value = run('RetryScheduled', {
    attemptNumber: 3,
    nextAttemptAtUtc: at,
    error: {
      code: 'manual_retry',
      message: 'The invocation was queued for a manual retry.',
      reason: null,
    },
  })
  expect(runResult(value, 3)).toMatchObject({
    label: 'Retry requested',
    detail: 'after 3 attempts',
  })
  expect(runMessage(value)).toBeUndefined()
  // The note stays while the new attempt starts and runs.
  expect(runMessage({ ...value, state: 'Dispatching' })).toBeUndefined()
  expect(runMessage({ ...value, state: 'Running' })).toBeUndefined()
})

it('keeps the message of the code, also when it uses a code of the server', () => {
  const skipped = { code: 'timer_concurrency_forbid', message: 'Out of stock.', reason: null }
  expect(runMessage(run('Skipped', { error: skipped }))).toMatch(/one run at a time/)
  expect(runMessage(run('Failed', { error: skipped }))).toBe('Out of stock.')
})

it('says why the function did not start for a run, and trusts only the reason', () => {
  const error = { code: 'activation_failed', message: 'Too late.', reason: 'ErrImagePull' }
  for (const state of ['Pending', 'RetryScheduled', 'Failed'] as const)
    expect(runMessage(run(state, { error }))).toMatch(
      /^The function did not start\. The image could not be pulled/,
    )
  // The code of the tenant can use the same code, but it cannot give a reason.
  expect(runMessage(run('Failed', { error: { ...error, reason: null } }))).toBe('Too late.')
})

it('says in its own words that no instance took a run, but not for the same code of the tenant', () => {
  const error = { code: 'capacity_exhausted', message: 'No Function Agent instance.', reason: null }
  const own = 'No instance of the function could take this run.'
  expect(runMessage(run('Pending', { error }))).toBe(`${own} vPole tries again.`)
  expect(runMessage(run('Pending', { attemptNumber: 2, error }))).toBe(`${own} vPole tries again.`)
  expect(runMessage(run('Failed', { error }))).toBe(own)
  expect(runMessage(run('Failed', { attemptStartedAtUtc: at, error }))).toBe(error.message)
  expect(runMessage(run('Dispatching', { error }))).toBe(`${own} vPole tries again.`)
  // The attempt before could have run, and its error stays until the next one starts.
  for (const attemptNumber of [1, 2])
    expect(runMessage(run('RetryScheduled', { attemptNumber, error }))).toBe(error.message)
  expect(runMessage(run('Dispatching', { attemptNumber: 2, error }))).toBe(error.message)
})

it.each([
  ['not-retryable', true],
  ['revision-not-active', true],
  ['timer-not-active', true],
  ['not-found', true],
  ['concurrency-forbidden', undefined],
  ['timer-changed', undefined],
  ['app-changed', undefined],
  ['changed', undefined],
])('explains the refusal %s in its own words', (code, final) => {
  const refusal = retryRefusal(
    new ApiError('Title of the server', 409, {}, `function-apps.invocation.${code}`),
  )
  expect(refusal?.text).not.toBe('Title of the server')
  expect(refusal?.final).toBe(final)
})

it('shows another failure as it came', () => {
  expect(retryRefusal(new ApiError('No permission.', 403))).toEqual({ text: 'No permission.' })
  expect(retryRefusal(null)).toBeUndefined()
  // The request can have arrived although its answer did not.
  expect(retryRefusal(new TypeError('Failed to fetch'))?.text).toMatch(/may be accepted already/)
})

it.each([502, 504])('says that the result is unknown after a %i of a gateway', (status) => {
  const refusal = retryRefusal(new ApiError('<html>Bad gateway</html>', status))
  expect(refusal?.text).toMatch(/may be accepted already/)
  expect(refusal?.final).toBeUndefined()
})

it.each([
  [400, 'less than 1 s'],
  [38_000, '38 s'],
  [120_000, '2 min'],
  [125_000, '2 min 5 s'],
  [5_400_000, '1 h 30 min'],
  [86_400_000, '24 h'],
])('writes %i ms as "%s"', (milliseconds, text) => {
  expect(duration(milliseconds)).toBe(text)
})
