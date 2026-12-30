// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { ApiError } from '../../api/transport'
import { attemptsText, isAnswerLost, runInTheWay, startRefusal } from './startModel'
import type { FunctionRun, TimerTrigger } from './types'

const timer = (concurrencyPolicy: TimerTrigger['concurrencyPolicy']) =>
  ({ triggerId: 'trigger', concurrencyPolicy }) as TimerTrigger
const run = (id: string, state: FunctionRun['state'], values: Partial<FunctionRun> = {}) =>
  ({ id, state, triggerId: 'trigger', startedBy: null, ...values }) as FunctionRun
const ada = { userId: 'user-ada', email: 'ada@example.com' }

it('only an unfinished run of the same timer is in the way', () => {
  const others = [
    run('done', 'Succeeded', { startedBy: ada }),
    run('failed', 'Failed'),
    run('skipped', 'Skipped'),
    run('other', 'Running', { triggerId: 'another', startedBy: ada }),
  ]
  expect(runInTheWay(timer('Forbid'), others)).toBeUndefined()
  for (const state of ['Pending', 'Dispatching', 'Running', 'RetryScheduled'] as const)
    expect(runInTheWay(timer('Forbid'), [...others, run('busy', state)])?.id).toBe('busy')
})

it('a timer that allows overlaps waits only for a run that a person started', () => {
  const planned = run('planned', 'Running')
  const byHand = run('by-hand', 'Pending', { startedBy: ada })
  expect(runInTheWay(timer('Allow'), [planned])).toBeUndefined()
  expect(runInTheWay(timer('Allow'), [planned, byHand])?.id).toBe('by-hand')
  expect(runInTheWay(timer('Forbid'), [planned, byHand])?.id).toBe('by-hand')
})

it.each([
  [1, [30], 'If it fails, vPole does not try again.'],
  [2, [30, 60], 'If it fails, vPole makes up to 2 attempts in all, and waits 30 s between them.'],
  [
    3,
    [30, 60],
    'If it fails, vPole makes up to 3 attempts in all, and waits 30 s to 1 min between them.',
  ],
  [5, [86400], 'If it fails, vPole makes up to 5 attempts in all, and waits 24 h between them.'],
  [3, [], 'If it fails, vPole makes up to 3 attempts in all.'],
  [3, [0, 0], 'If it fails, vPole makes up to 3 attempts in all.'],
])('says what happens after a failure: %i attempts, waits %j', (maxAttempts, waits, text) => {
  expect(attemptsText({ maxAttempts, backoffSeconds: waits })).toBe(text)
})

it('a lost answer is no refusal, because the run may have started', () => {
  for (const error of [new TypeError('Failed to fetch'), new ApiError('<html>', 502)]) {
    expect(isAnswerLost(error)).toBe(true)
    expect(startRefusal(error)?.text).toMatch(/may have started already/)
    expect(startRefusal(error)?.final).toBeUndefined()
  }
  expect(isAnswerLost(new ApiError('Busy.', 503))).toBe(false)
  expect(startRefusal(new ApiError('Busy.', 503))).toEqual({ text: 'Busy.' })
  expect(isAnswerLost(null)).toBe(false)
  expect(startRefusal(null)).toBeUndefined()
})
