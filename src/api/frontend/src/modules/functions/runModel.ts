// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import type { StatusTone } from '../../ui/components'
import { startReason } from './startReasons'
import { clockAt, duration } from './times'
import type { FunctionRelease, FunctionRun, TimerTrigger } from './types'

/** The timer that started a run, as its release has it. */
export function timerOf(
  run: FunctionRun,
  releases: readonly FunctionRelease[] | null,
): TimerTrigger | undefined {
  const trigger = releases
    ?.find(({ id }) => id === run.revisionId)
    ?.spec.handlers.find((handler) => handler.trigger.triggerId === run.triggerId)?.trigger
  return trigger?.type === 'timer' ? trigger : undefined
}

/** Whether the server still works on a run. */
export const isUnfinished = ({ state }: Pick<FunctionRun, 'state'>) =>
  ['Pending', 'Dispatching', 'Running', 'RetryScheduled'].includes(state)

/** Whether a row still shows the failure that a person has retried, because the list was not read again yet. */
export const isRetriedFailure = (run: FunctionRun, retried?: FunctionRun) =>
  run.id === retried?.id && run.state === 'Failed' && run.attemptNumber === retried.attemptNumber

export interface RunResult {
  label: string
  tone: StatusTone
  detail?: string
}

const attempts = (count: number) => `${count} ${count === 1 ? 'attempt' : 'attempts'}`
const next = ({ nextAttemptAtUtc }: FunctionRun) =>
  nextAttemptAtUtc ? `next at ${clockAt(nextAttemptAtUtc)}` : ''

/** The state of a run in words. `most` is how many attempts its timer allows, when that is known. */
export function runResult(run: FunctionRun, most?: number): RunResult {
  const { attemptNumber: attempt, attemptStartedAtUtc: started, completedAtUtc: ended } = run
  switch (run.state) {
    case 'Pending':
      return { label: 'Waiting', tone: 'info', detail: next(run) }
    case 'Dispatching':
      return { label: 'Starting', tone: 'info', detail: attempt > 1 ? `attempt ${attempt}` : '' }
    case 'Running':
      return {
        label: 'Running',
        tone: 'info',
        detail: [attempt > 1 && `attempt ${attempt}`, started && `since ${clockAt(started)}`]
          .filter(Boolean)
          .join(', '),
      }
    case 'RetryScheduled':
      // The server keeps the reason of the last failure, or says that a person asked for the retry.
      if (run.error?.code === 'manual_retry')
        return { label: 'Retry requested', tone: 'info', detail: `after ${attempts(attempt)}` }
      return {
        label: 'Retrying',
        tone: 'warning',
        // A run that a person retried can have more attempts than its timer allows.
        detail: `attempt ${attempt}${most && attempt <= most ? ` of ${most}` : ''} failed, ${next(run)}`,
      }
    case 'Succeeded':
      return {
        label: 'Succeeded',
        tone: 'done',
        detail: [
          started && ended && `in ${duration(Date.parse(ended) - Date.parse(started))}`,
          attempt > 1 && `attempt ${attempt}`,
        ]
          .filter(Boolean)
          .join(', '),
      }
    case 'Failed':
      return { label: 'Failed', tone: 'danger', detail: `after ${attempts(attempt)}` }
    case 'Skipped':
      return { label: 'Skipped', tone: 'neutral' }
    case 'Cancelled':
      return { label: 'Canceled', tone: 'neutral' }
  }
}

/**
 * Whether the error is of vPole itself, because the code of the tenant had no part in it. It can use the same codes.
 * A run that waits for its next attempt does not say whether the last one started. Its error stays while the next one
 * is starting, so only the first attempt is sure then.
 */
const neverStarted = ({ state, attemptNumber, attemptStartedAtUtc }: FunctionRun) =>
  !attemptStartedAtUtc &&
  (state === 'Pending' || state === 'Failed' || (state === 'Dispatching' && attemptNumber === 1))

/** Why a run did not succeed. The code of the tenant can write the message, so it is only text. */
export function runMessage(run: FunctionRun) {
  const { state, error } = run
  // The server keeps this note until the new attempt ends. It is no reason.
  if (!error || (isUnfinished({ state }) && error.code === 'manual_retry')) return undefined
  const reason = startReason(error.reason)
  if (reason) return `The function did not start. ${reason}`
  if (state === 'Skipped' && error.code === 'timer_concurrency_forbid')
    return 'The previous run was still going, and the timer allows one run at a time.'
  if (error.code === 'capacity_exhausted' && neverStarted(run))
    return `No instance of the function could take this run.${isUnfinished(run) ? ' vPole tries again.' : ''}`
  return error.message
}

const changed = 'It changed at the same moment, so nothing was started. Try again.'
/** Why the server refused something. `final` when another try cannot help. */
export interface Refusal {
  text: string
  final?: true
}
const refusals: Record<string, Refusal> = {
  'not-retryable': {
    text: 'This run is not failed any more, so it cannot be retried.',
    final: true,
  },
  'revision-not-active': {
    text: 'The release of this run is not live any more, so it cannot be retried.',
    final: true,
  },
  'timer-not-active': {
    text: 'The timer of this run is not active any more, so it cannot be retried.',
    final: true,
  },
  'not-found': { text: 'vPole does not keep this run any more.', final: true },
  'concurrency-forbidden': {
    text: 'Another run of this timer is not finished, and the timer allows one run at a time. Try again when it ends.',
  },
  'timer-changed': { text: changed },
  'app-changed': { text: changed },
  changed: { text: changed },
}
const prefix = 'function-apps.invocation.'
/** Why a run is not repeated. */
export function retryRefusal(error: unknown): Refusal | undefined {
  if (!error) return undefined
  const code =
    error instanceof ApiError && error.code.startsWith(prefix)
      ? error.code.slice(prefix.length)
      : ''
  if (Object.hasOwn(refusals, code)) return refusals[code]
  // A gateway in front of vPole can also lose the answer after the request arrived.
  if (!(error instanceof ApiError) || [502, 504].includes(error.status))
    return {
      text: 'vPole did not answer, so the retry may be accepted already. You can try again: one failure is never retried twice.',
    }
  return { text: error.message }
}
