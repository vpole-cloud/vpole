// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import type { StatusTone } from '../../ui/components'
import { startReason } from './startReasons'
import type {
  FunctionApp,
  FunctionAppStatus,
  FunctionDetails,
  FunctionRelease,
  HandlerCounts,
  ReleaseFailure,
  UsageBucket,
} from './types'

/**
 * The one status of a function, in words. "Ready" means that a release is live: its container answered when it
 * started. It says nothing about the deployment after that, so the page shows a failure of it separately.
 */
export const functionStatuses: Record<FunctionAppStatus, { label: string; tone: StatusTone }> = {
  Prepared: { label: 'Not configured yet', tone: 'neutral' },
  Provisioning: { label: 'Creating', tone: 'info' },
  Ready: { label: 'Ready', tone: 'done' },
  Updating: { label: 'Updating', tone: 'info' },
  Suspended: { label: 'Suspended', tone: 'neutral' },
  Failed: { label: 'Failed', tone: 'danger' },
  Deleting: { label: 'Deleting', tone: 'info' },
}

/** Whether the server may change the function soon without another request. */
export const isChanging = ({ status }: Pick<FunctionApp, 'status'>) =>
  ['Provisioning', 'Updating', 'Deleting'].includes(status)

/**
 * The release that answers calls and starts timers now. A function that is being deleted keeps its active release,
 * but its address and its timers are already off.
 */
export const servingRelease = ({ functionApp, activeRevision }: FunctionDetails) =>
  ['Ready', 'Updating'].includes(functionApp.status) ? activeRevision : null

/** "2 HTTP, 1 timer". */
export const handlersText = ({ http, timer }: HandlerCounts) =>
  [http > 0 && `${http} HTTP`, timer > 0 && `${timer} ${timer === 1 ? 'timer' : 'timers'}`]
    .filter(Boolean)
    .join(', ') || 'None'

/** What went wrong with a release. The message of the server has the details. */
const failures: Record<string, string> = {
  activation: 'The release could not become live.',
  promotion: 'The release could not become live.',
  'agent-metadata': 'The container does not match the configuration of the release.',
  'kubernetes-apply': 'The cluster did not accept the release.',
  'placement-mismatch': 'The release does not belong to the place where this function runs.',
  readiness: 'The container did not become ready.',
  'resource-deployment': 'The deployment of the function failed.',
  'start-retries-exhausted': 'vPole tried to start the release several times.',
}
export const failureText = ({ code, reason }: ReleaseFailure) =>
  startReason(reason) ?? (Object.hasOwn(failures, code) ? failures[code] : undefined)

/** The newest release when it failed. The status of the function does not say it while an older one is live. */
export function failedRelease(releases: readonly FunctionRelease[] | null) {
  const newest = releases?.[0]
  return newest?.status.type === 'failed'
    ? { number: newest.revisionNumber, failure: newest.status.failure }
    : undefined
}

export interface HandlerUsage {
  invocations: number
  failedAttempts: number
  skipped: number
}
const usageKey = (name: string, kind: UsageBucket['triggerKind']) => `${kind}:${name}`

/** What each handler did from the hour `from` on, over all releases. */
export function usageByHandler(buckets: readonly UsageBucket[], from: number) {
  const all = new Map<string, HandlerUsage>()
  for (const bucket of buckets) {
    // Counts that stay after an interrupted read can begin earlier.
    if (Date.parse(bucket.hourUtc) < from) continue
    const key = usageKey(bucket.handlerName, bucket.triggerKind)
    const sum = all.get(key) ?? { invocations: 0, failedAttempts: 0, skipped: 0 }
    sum.invocations += bucket.invocationCount
    sum.failedAttempts += bucket.failedAttemptCount
    sum.skipped += bucket.skippedCount
    all.set(key, sum)
  }
  return (name: string, kind: UsageBucket['triggerKind']): HandlerUsage =>
    all.get(usageKey(name, kind)) ?? { invocations: 0, failedAttempts: 0, skipped: 0 }
}

const hour = 3600000
/** The first of the 24 hours that the page counts, the current one included. */
export const firstHour = (now: number) => (Math.floor(now / hour) - 23) * hour

export interface HourUse {
  /** The start of the hour, in milliseconds. */
  at: number
  succeeded: number
  failed: number
}
/** The attempts in each of the 24 hours from `from`, also in those without any. */
export function usageByHour(buckets: readonly UsageBucket[], from: number): HourUse[] {
  const hours = Array.from({ length: 24 }, (_, index) => ({
    at: from + index * hour,
    succeeded: 0,
    failed: 0,
  }))
  for (const bucket of buckets) {
    const item = hours[Math.floor((Date.parse(bucket.hourUtc) - from) / hour)]
    if (!item) continue
    item.succeeded += bucket.succeededAttemptCount
    item.failed += bucket.failedAttemptCount
  }
  return hours
}

/** The top of an axis from zero: 1, 2 or 5 with zeros, and even, so that its half is a whole number too. */
export function axisTop(highest: number) {
  if (highest <= 2) return 2
  const power = 10 ** Math.floor(Math.log10(highest))
  const top = [1, 2, 4, 5, 10].map((step) => step * power).find((value) => value >= highest)!
  return top % 2 ? top + 1 : top
}

const deletionRefusals: Record<string, string> = {
  'version-changed':
    'The function got a new release after this page read it, so nothing was deleted. You can delete it with that release now.',
  'connections-not-confirmed':
    'Its connections changed, so nothing was deleted. Check the list again before you delete the function.',
  'deletion-changed':
    'The function changed at the same moment, so nothing was deleted. You can try again.',
  'secret-bindings-removal-required':
    'Git manages the access of this function to a secret, so nothing was deleted. Remove that binding in the Git repository first, and then delete the function.',
}
/** Why the server did not delete a function. */
export function deletionRefusal(error: unknown) {
  if (!(error instanceof Error)) return undefined
  // A gateway in front of vPole can also lose the answer after the request arrived.
  if (!(error instanceof ApiError) || [502, 504].includes(error.status))
    return 'vPole did not answer, so the deletion may have started already. You can try again.'
  const code = error.code.replace('function-apps.', '')
  return Object.hasOwn(deletionRefusals, code) ? deletionRefusals[code] : error.message
}
