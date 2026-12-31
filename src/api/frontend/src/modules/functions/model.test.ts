// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { ApiError } from '../../api/transport'
import {
  axisTop,
  deletionRefusal,
  failedRelease,
  firstHour,
  handlersText,
  servingRelease,
  usageByHandler,
  usageByHour,
} from './model'
import type { FunctionDetails, FunctionRelease, UsageBucket } from './types'

const bucket = (values: Partial<UsageBucket>): UsageBucket => ({
  hourUtc: '2026-12-29T10:00:00Z',
  handlerName: 'report',
  triggerKind: 'Timer',
  invocationCount: 1,
  succeededAttemptCount: 1,
  failedAttemptCount: 0,
  skippedCount: 0,
  ...values,
})

it('adds up a handler from an hour on, and tells it from another trigger of the same name', () => {
  const usage = usageByHandler(
    [
      bucket({ failedAttemptCount: 2 }),
      bucket({ hourUtc: '2026-12-29T11:00:00Z', failedAttemptCount: 1, skippedCount: 4 }),
      bucket({ triggerKind: 'Http', invocationCount: 50 }),
      bucket({ hourUtc: '2026-12-29T09:00:00Z', invocationCount: 1000 }),
    ],
    Date.parse('2026-12-29T10:00:00Z'),
  )
  expect(usage('report', 'Timer')).toEqual({ invocations: 2, failedAttempts: 3, skipped: 4 })
  expect(usage('report', 'Http').invocations).toBe(50)
  expect(usage('other', 'Http')).toEqual({ invocations: 0, failedAttempts: 0, skipped: 0 })
})

it('gives each of the 24 hours a place, and leaves out what is older', () => {
  const from = firstHour(Date.parse('2026-12-29T10:59:00Z'))
  expect(new Date(from).toISOString()).toBe('2026-12-28T11:00:00.000Z')
  const hours = usageByHour(
    [
      bucket({ succeededAttemptCount: 3, failedAttemptCount: 1 }),
      bucket({ hourUtc: '2026-12-28T10:00:00Z' }),
    ],
    from,
  )
  expect(hours).toHaveLength(24)
  expect(hours[23]).toMatchObject({ succeeded: 3, failed: 1 })
  expect(hours.reduce((sum, { succeeded }) => sum + succeeded, 0)).toBe(3)
})

it.each([
  [1, 2],
  [3, 4],
  [5, 6],
  [9, 10],
  [17, 20],
  [160, 200],
  [4100, 5000],
])('ends the axis of %i at %i, whose half is a whole number', (highest, top) => {
  expect(axisTop(highest)).toBe(top)
})

it.each([
  ['Ready', true],
  ['Updating', true],
  ['Suspended', false],
  ['Failed', false],
  ['Deleting', false],
] as const)('a function with an active release that is %s serves: %s', (status, serves) => {
  const activeRevision = { revisionNumber: 4 } as FunctionRelease
  const details = { functionApp: { status }, activeRevision } as FunctionDetails
  expect(servingRelease(details)).toBe(serves ? activeRevision : null)
})

it('names a failure only while the newest release has it', () => {
  const release = (revisionNumber: number, status: FunctionRelease['status']) =>
    ({ revisionNumber, status }) as FunctionRelease
  const failed = release(5, {
    type: 'failed',
    failure: { code: 'readiness', message: 'No answer.', reason: null },
  })
  const live = release(6, { type: 'active', readyAtUtc: '2026-12-29T10:00:00Z' })
  expect(failedRelease([failed])).toMatchObject({ number: 5 })
  expect(failedRelease([live, failed])).toBeUndefined()
  expect(failedRelease(null)).toBeUndefined()
})

it.each([
  [{ http: 2, timer: 1 }, '2 HTTP, 1 timer'],
  [{ http: 0, timer: 2 }, '2 timers'],
  [{ http: 0, timer: 0 }, 'None'],
])('says %o as "%s"', (counts, text) => {
  expect(handlersText({ revisionNumber: 1, isActive: true, ...counts })).toBe(text)
})

it.each([
  ['version-changed', /got a new release/],
  ['connections-not-confirmed', /connections changed/],
  ['deletion-changed', /changed at the same moment/],
  ['secret-bindings-removal-required', /in the Git repository first/],
])('says why a function was not deleted: %s', (code, text) => {
  expect(deletionRefusal(new ApiError('Server title', 409, {}, `function-apps.${code}`))).toMatch(
    text,
  )
})

it.each([
  new TypeError('Failed to fetch'),
  new ApiError('<html>Bad gateway</html>', 502),
  new ApiError('<html>Timeout</html>', 504),
])('says that the result of a deletion is unknown without an answer: %s', (error) => {
  expect(deletionRefusal(error)).toMatch(/may have started already/)
})

it('shows another failure of a deletion as it came', () => {
  expect(deletionRefusal(new ApiError('No permission.', 403))).toBe('No permission.')
  expect(deletionRefusal(null)).toBeUndefined()
})
