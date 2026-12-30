// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { isUnfinished, type Refusal } from './runModel'
import { duration } from './times'
import type { FunctionRun, TimerTrigger } from './types'

/** The run because of which the server would not start this timer now, as far as the page knows. */
export function runInTheWay(
  { triggerId, concurrencyPolicy }: TimerTrigger,
  runs: readonly FunctionRun[],
) {
  const unfinished = runs.filter((run) => run.triggerId === triggerId && isUnfinished(run))
  return (
    unfinished.find(({ startedBy }) => startedBy) ??
    (concurrencyPolicy === 'Forbid' ? unfinished[0] : undefined)
  )
}

/** What happens after a failed attempt. */
export function attemptsText({ maxAttempts, backoffSeconds }: TimerTrigger['retry']) {
  if (maxAttempts === 1) return 'If it fails, vPole does not try again.'
  // The last wait stands for all later ones, and more waits than attempts are never used.
  const waits = backoffSeconds.slice(0, maxAttempts - 1).filter((seconds) => seconds > 0)
  const [shortest, longest] = [Math.min(...waits), Math.max(...waits)].map((seconds) =>
    duration(seconds * 1000),
  )
  const between = !waits.length
    ? ''
    : shortest === longest
      ? `, and waits ${longest} between them`
      : `, and waits ${shortest} to ${longest} between them`
  return `If it fails, vPole makes up to ${maxAttempts} attempts in all${between}.`
}

const refusals: Record<string, Refusal> = {
  'function-apps.not-found': { text: 'This function does not exist any more.', final: true },
  // The page sends only which function it means, so this never stands for a newer release.
  'function-apps.version-changed': {
    text: 'This function was deleted, and another one has its name now. Nothing was started.',
    final: true,
  },
  'function-apps.handler.not-found': {
    text: 'The live release does not have this handler any more.',
    final: true,
  },
  'function-apps.run.not-a-timer': {
    text: 'This handler has no timer in the live release any more.',
    final: true,
  },
  'function-apps.run.no-active-revision': {
    text: 'No release is live, so nothing can run.',
    final: true,
  },
  'function-apps.run.timer-not-active': {
    text: 'This timer is not active any more, so it cannot run.',
    final: true,
  },
  'function-apps.run.concurrency-forbidden': {
    text: 'Another run of this timer is not finished, and the timer allows one run at a time. Try again when it ends.',
  },
  'function-apps.run.already-requested': {
    text: 'A run that a person started is not finished. Try again when it ends.',
  },
}

/** Whether nobody knows if the server got the request. A gateway in front of vPole can also lose the answer. */
export const isAnswerLost = (error: unknown) =>
  Boolean(error) && (!(error instanceof ApiError) || [502, 504].includes(error.status))

/** Why no run was started. */
export function startRefusal(error: unknown): Refusal | undefined {
  if (!error) return undefined
  if (isAnswerLost(error))
    return {
      text: 'vPole did not answer, so the run may have started already. You can try again: this does not start a second one.',
    }
  const { code, message } = error as ApiError
  return Object.hasOwn(refusals, code) ? refusals[code] : { text: message }
}
