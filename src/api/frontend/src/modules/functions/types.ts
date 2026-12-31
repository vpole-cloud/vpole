// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GitOpsStatus } from '../../data/gitOps'

export type FunctionAppStatus =
  'Prepared' | 'Provisioning' | 'Ready' | 'Updating' | 'Suspended' | 'Failed' | 'Deleting'

/** How many handlers one release has: the live one, or the newest one when none is live. */
export interface HandlerCounts {
  revisionNumber: number
  isActive: boolean
  http: number
  timer: number
}

export interface FunctionApp {
  id: string
  name: string
  resourceGroupId: string
  /** The part of the address that all routes of this function share. */
  functionRoute: string
  /** The version of the function: the number of its newest release, or 0 without one. */
  revision: number
  activeRevisionId: string | null
  pendingRevisionId: string | null
  status: FunctionAppStatus
  tags: string[]
  createdAtUtc: string
  updatedAtUtc: string
  gitOps: GitOpsStatus | null
  /** Null while the function has no release. */
  handlerCounts: HandlerCounts | null
}

export interface HttpTrigger {
  type: 'http'
  triggerId: string
  route: string
  methods: string[]
  exposure: 'Internal' | 'Public'
}
export interface TimerTrigger {
  type: 'timer'
  triggerId: string
  cron: string
  timeZone: string
  concurrencyPolicy: 'Allow' | 'Forbid'
  misfirePolicy: 'Skip' | 'FireOnce'
  scheduleVersion: number
  retry: { maxAttempts: number; backoffSeconds: number[] }
}

export interface FunctionHandler {
  name: string
  maxConcurrencyPerInstance: number
  trigger: HttpTrigger | TimerTrigger
}

/** The code names the problem. The message can come from the container of the tenant, so it is only text. */
export interface ReleaseFailure {
  code: string
  message: string
  /** Why no instance became ready, in the words of Kubernetes. Only vPole sets it. */
  reason: string | null
}

export type ReleaseStatus =
  | {
      type: 'provisioning'
      startFailures?: { count: number; lastFailedAtUtc: string; lastFailure: ReleaseFailure } | null
    }
  | { type: 'ready' | 'active' | 'retired'; readyAtUtc: string }
  | { type: 'draining'; readyAtUtc: string; drainingSinceUtc: string | null }
  | { type: 'failed'; failure: ReleaseFailure }

interface ComputeValues {
  cpuMillis: number
  memoryMi: number
}

/** The API calls it a revision. */
export interface FunctionRelease {
  id: string
  revisionNumber: number
  status: ReleaseStatus
  createdAtUtc: string
  spec: {
    image: {
      server: string
      name: string
      tag: string
      digest: string | null
      /** The server joins it from the other parts. */
      reference: string
    }
    configuration: {
      environmentVariables: Record<string, string>
      /** A write takes the name of the secret. It is null when the secret no longer exists. */
      secretReferences: Record<string, { secretId: string; secret: string | null; key: string }>
    }
    resources: { requests: ComputeValues; limits: ComputeValues }
    scaling: {
      minInstances: number
      maxInstances: number
      /** vPole adds an instance when each one has more calls than this. */
      targetConcurrencyPerInstance: number
      maxConcurrencyPerInstance: number
      scaleDownDelaySeconds: number
      activationTimeoutSeconds: number
    }
    handlers: FunctionHandler[]
    internetAccess: boolean
  }
}

type Written<T> = Omit<T, 'triggerId' | 'timeZone' | 'scheduleVersion'>
export interface WrittenHandler extends Omit<FunctionHandler, 'trigger'> {
  trigger: Written<HttpTrigger> | Written<TimerTrigger>
}
/** What a write takes. The server refuses the fields that only its reads have. */
export interface FunctionSpec extends Pick<
  FunctionRelease['spec'],
  'resources' | 'scaling' | 'internetAccess'
> {
  image: { server: string; name: string; tag: string }
  configuration: {
    environmentVariables: Record<string, string>
    secretReferences: Record<string, { secret: string; key: string }>
  }
  handlers: WrittenHandler[]
}

export interface FunctionDetails {
  functionApp: FunctionApp
  activeRevision: FunctionRelease | null
  pendingRevision: FunctionRelease | null
  /** What the routes of the public handlers follow; null when this installation has no such address. */
  publicUrl: string | null
}

/** What one handler of one release did in one hour. */
export interface UsageBucket {
  hourUtc: string
  handlerName: string
  triggerKind: 'Http' | 'Timer'
  invocationCount: number
  /** Attempts, not runs: a run that is repeated twice and fails counts three. */
  succeededAttemptCount: number
  failedAttemptCount: number
  skippedCount: number
}

/** One start of a timer handler, with all its attempts. The API calls it an invocation. */
export interface FunctionRun {
  id: string
  revisionId: string
  triggerId: string
  handlerName: string
  scheduledForUtc: string
  /** Planned times after this one that had passed too when the timer could start again. This run stands for them. */
  missedOccurrenceCount: number
  state:
    | 'Pending'
    | 'Dispatching'
    | 'Running'
    | 'RetryScheduled'
    | 'Succeeded'
    | 'Failed'
    | 'Skipped'
    | 'Cancelled'
  attemptNumber: number
  attemptStartedAtUtc: string | null
  completedAtUtc: string | null
  nextAttemptAtUtc: string | null
  /** The code and the message can come from the code of the tenant, so they are only text. The reason cannot. */
  error: ReleaseFailure | null
  /** Who started this run by hand. Null for a planned run. */
  startedBy: { userId: string; email: string | null } | null
}
