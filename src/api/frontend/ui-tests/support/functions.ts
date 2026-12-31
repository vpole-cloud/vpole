// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  FunctionHandler,
  FunctionRelease,
  FunctionRun,
  HttpTrigger,
  ReleaseStatus,
  TimerTrigger,
} from '../../src/modules/functions/types'
import { lastPlannedTime } from '../../src/data/cronSchedule'
import type { GitOpsStatus } from '../../src/data/gitOps'
import type { ResourceDeletionConnections } from '../../src/data/resourceDeletion'
import type { FakePoleApi } from './fakePoleApi'
import {
  auditPage,
  availableComputeProfile,
  largerComputeProfile,
  placement,
  type resourceGroup,
} from './resources'
import { page } from './world'

const created = '2026-11-01T09:00:00Z'
const hour = 3600000
type Group = Pick<ReturnType<typeof resourceGroup>, 'id' | 'defaultIsolationScopeId'>

export const httpHandler = (name: string, trigger: Partial<HttpTrigger> = {}): FunctionHandler => ({
  name,
  maxConcurrencyPerInstance: 8,
  trigger: {
    type: 'http',
    triggerId: `trigger-${name}`,
    route: name,
    methods: ['POST'],
    exposure: 'Public',
    ...trigger,
  },
})

export const timerHandler = (
  name: string,
  cron: string,
  trigger: Partial<TimerTrigger> = {},
): FunctionHandler => ({
  name,
  maxConcurrencyPerInstance: 1,
  trigger: {
    type: 'timer',
    triggerId: `trigger-${name}`,
    cron,
    timeZone: 'UTC',
    concurrencyPolicy: 'Forbid',
    misfirePolicy: 'Skip',
    scheduleVersion: 1,
    retry: { maxAttempts: 3, backoffSeconds: [30, 60] },
    ...trigger,
  },
})

const releaseImage = <T extends Omit<FunctionRelease['spec']['image'], 'reference'>>(image: T) => {
  const { server, name, tag, digest } = image
  return { ...image, reference: `${server}/${name}${digest ? `@${digest}` : `:${tag}`}` }
}

/** One release of a function, as the server sends it. */
export const functionRelease = (
  functionAppId: string,
  revisionNumber: number,
  handlers: FunctionHandler[],
  status: ReleaseStatus = { type: 'active', readyAtUtc: created },
  {
    createdAtUtc = created,
    image,
    ...spec
  }: Partial<Omit<FunctionRelease['spec'], 'image'>> & {
    createdAtUtc?: string
    image?: Partial<FunctionRelease['spec']['image']>
  } = {},
) => ({
  id: `${functionAppId}-release-${revisionNumber}`,
  functionAppId,
  revisionNumber,
  createdAtUtc,
  status,
  spec: {
    image: releaseImage({
      server: 'registry.example.com',
      name: `shop/${functionAppId}`,
      tag: `1.${revisionNumber}.0`,
      digest: null,
      pullSecretName: null,
      ...image,
    }),
    runtimeProtocolVersion: '1.0',
    configuration: { environmentVariables: {}, secretReferences: {} },
    resources: {
      requests: { cpuMillis: 100, memoryMi: 128 },
      limits: { cpuMillis: 500, memoryMi: 512 },
    },
    scaling: {
      minInstances: 0,
      maxInstances: 5,
      targetConcurrencyPerInstance: 4,
      maxConcurrencyPerInstance: 8,
      scaleDownDelaySeconds: 60,
      activationTimeoutSeconds: 30,
    },
    handlers,
    internetAccess: false,
    ...spec,
  },
})
export type Release = ReturnType<typeof functionRelease>

/** A function with its releases, newest first; its status and live release follow from them. */
export const functionApp = (
  id: string,
  group: Group,
  releases: Release[],
  changes: { name?: string; status?: string; gitOps?: GitOpsStatus | null } = {},
) => {
  const name = changes.name ?? id
  const active = releases.find(({ status }) => status.type === 'active') ?? null
  const pending =
    releases.find(({ status }) => ['provisioning', 'ready'].includes(status.type)) ?? null
  const counted = active ?? releases[0]
  const count = (type: string) =>
    counted.spec.handlers.filter(({ trigger }) => trigger.type === type).length
  return {
    id,
    tenantId: 'tenant-a',
    resourceGroupId: group.id,
    placement: { resourceDeploymentId: `${id}-deployment`, runtimeCellId: 'cell-1' },
    name,
    functionRoute: name,
    activeRevisionId: active?.id ?? null,
    pendingRevisionId: pending?.id ?? null,
    nextRevisionNumber: (releases[0]?.revisionNumber ?? 0) + 1,
    revision: releases[0]?.revisionNumber ?? 0,
    desiredState: releases.length ? 'Enabled' : 'Prepared',
    status:
      changes.status ??
      (!releases.length
        ? 'Prepared'
        : pending
          ? active
            ? 'Updating'
            : 'Provisioning'
          : active
            ? 'Ready'
            : 'Failed'),
    admittedQuota: {
      functionAppCount: 1,
      totalCpuMillis: 500,
      totalMemoryMi: 640,
      workloadInstances: 5,
    },
    tags: [] as string[],
    createdAtUtc: created,
    updatedAtUtc: created,
    gitOps: changes.gitOps ?? null,
    handlerCounts: counted
      ? {
          revisionNumber: counted.revisionNumber,
          isActive: counted === active,
          http: count('http'),
          timer: count('timer'),
        }
      : null,
  }
}
export type FunctionAppFixture = ReturnType<typeof functionApp>

export const functionDetails = (
  app: FunctionAppFixture,
  releases: Release[],
  /** The setting of the installation; null when nobody set it. */
  address: string | null = 'https://functions.example.com',
) => ({
  functionApp: app,
  activeRevision: releases.find(({ id }) => id === app.activeRevisionId) ?? null,
  pendingRevision: releases.find(({ id }) => id === app.pendingRevisionId) ?? null,
  publicUrl: address && `${address}/functions/${app.functionRoute}`,
})

/** What one handler did in the hour that began `hoursAgo` full hours before the current one. */
export const usageBucket = (
  release: Release,
  handler: FunctionHandler,
  hoursAgo: number,
  counts: { invocations: number; failed?: number; retried?: number; skipped?: number },
) => {
  const { invocations, failed = 0, retried = 0, skipped = 0 } = counts
  const attempts = invocations + retried
  return {
    hourUtc: new Date((Math.floor(Date.now() / hour) - hoursAgo) * hour).toISOString(),
    revisionId: release.id,
    triggerId: handler.trigger.triggerId,
    handlerName: handler.name,
    triggerKind: handler.trigger.type === 'http' ? 'Http' : 'Timer',
    invocationCount: invocations,
    attemptCount: attempts,
    succeededAttemptCount: attempts - failed,
    failedAttemptCount: failed,
    skippedCount: skipped,
    executionDurationMilliseconds: attempts * 40,
  }
}

/** The four handlers of the mockup. */
export const shopHandlers = {
  create: httpHandler('create-order', { route: 'orders' }),
  status: httpHandler('order-status', { route: 'orders/{id}', methods: ['GET'] }),
  stock: timerHandler('sync-stock', '0 * * * *'),
  report: timerHandler('nightly-report', '0 3 * * *'),
}

/** A day of `shopHandlers`: quiet at night, with failures in a few hours. */
export const shopUsage = (release: Release) => {
  const calls = [
    42, 30, 18, 12, 9, 16, 14, 36, 72, 110, 130, 142, 143, 150, 160, 151, 132, 118, 110, 124, 132,
    125, 88, 60,
  ]
  const failed: Record<number, number> = { 5: 5, 9: 5, 12: 4, 15: 11, 16: 4, 21: 6 }
  return calls.flatMap((invocations, index) => {
    const ago = 23 - index
    const reads = Math.floor(invocations / 8)
    return [
      usageBucket(release, shopHandlers.create, ago, {
        invocations: invocations - reads,
        failed: failed[index],
      }),
      usageBucket(release, shopHandlers.status, ago, { invocations: reads }),
      usageBucket(release, shopHandlers.stock, ago, {
        invocations: 1,
        // The first attempt failed, and the second one succeeded.
        ...(index === 9 && { retried: 1, failed: 1 }),
      }),
      ...(index === 11
        ? [
            usageBucket(release, shopHandlers.report, ago, {
              invocations: 1,
              retried: 2,
              failed: 3,
            }),
          ]
        : []),
    ]
  })
}

type RunState = FunctionRun['state']
const minute = 60000
const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * minute).toISOString()

/** The last run of a timer handler that was planned `ago` minutes before now or earlier, with what its state requires. */
export const functionRun = (
  id: string,
  release: Release,
  handler: FunctionHandler,
  ago: number,
  state: RunState,
  changes: Partial<FunctionRun> = {},
) => {
  const ended = ['Succeeded', 'Failed', 'Skipped', 'Cancelled'].includes(state)
  const started = ['Succeeded', 'Failed', 'Running'].includes(state)
  const { trigger } = handler
  if (trigger.type !== 'timer') throw new Error(`${handler.name} has no timer.`)
  const planned = new Date(lastPlannedTime(trigger.cron, Date.now() - ago * minute)!).toISOString()
  const { nextAttemptAtUtc = state === 'RetryScheduled' ? minutesAgo(-1) : null } = changes
  return {
    id,
    revisionId: release.id,
    triggerId: handler.trigger.triggerId,
    handlerName: handler.name,
    scheduleVersion: 1,
    scheduledForUtc: planned,
    isPastDue: Boolean(changes.missedOccurrenceCount),
    missedOccurrenceCount: 0,
    state,
    attemptNumber: 1,
    createdAtUtc: planned,
    updatedAtUtc: planned,
    attemptStartedAtUtc: started ? planned : null,
    completedAtUtc: ended ? new Date(Date.parse(planned) + 38000).toISOString() : null,
    startedBy: null,
    ...changes,
    nextAttemptAtUtc,
    error: changes.error ? { retryable: state === 'RetryScheduled', ...changes.error } : null,
  }
}
export type RunFixture = ReturnType<typeof functionRun>

/** A run that a person started by hand `ago` minutes before now. */
export const startedRun = (
  id: string,
  release: Release,
  handler: FunctionHandler,
  ago: number,
  state: RunState,
  startedBy: NonNullable<FunctionRun['startedBy']>,
  changes: Partial<FunctionRun> = {},
) => {
  const at = minutesAgo(ago)
  const run = functionRun(id, release, handler, ago, state, { startedBy, ...changes })
  return {
    ...run,
    scheduledForUtc: at,
    createdAtUtc: at,
    updatedAtUtc: at,
    attemptStartedAtUtc: run.attemptStartedAtUtc && at,
    completedAtUtc: run.completedAtUtc && new Date(Date.parse(at) + 38000).toISOString(),
  }
}

/** The runs of the mockup: every result, and one failed run of a release that was replaced. */
export const shopRuns = (release: Release, replaced: Release) => {
  const { stock, report } = shopHandlers
  const failure = { code: 'connection', message: 'Could not connect to checkout-db.', reason: null }
  return [
    functionRun('run-running', release, stock, 0, 'Running'),
    functionRun('run-stock-ok', release, stock, 60, 'Succeeded'),
    functionRun('run-retrying', release, report, 0, 'RetryScheduled', {
      attemptNumber: 2,
      error: { code: 'timeout', message: 'The supplier did not answer in 30 s.', reason: null },
    }),
    functionRun('run-failed', release, report, 1440, 'Failed', {
      attemptNumber: 3,
      error: failure,
    }),
    functionRun('run-skipped', release, stock, 1500, 'Skipped', {
      error: {
        code: 'timer_concurrency_forbid',
        message: 'The previous Timer invocation is still active.',
        reason: null,
      },
    }),
    functionRun('run-late', release, report, 2880, 'Succeeded', { missedOccurrenceCount: 2 }),
    functionRun('run-replaced', replaced, report, 4320, 'Failed', {
      attemptNumber: 3,
      error: failure,
    }),
  ]
}
/** What the server answers with `failedOnly`. */
export const runsOf = (runs: readonly RunFixture[], failedOnly: string | null) =>
  failedOnly === 'true' ? runs.filter(({ state }) => state === 'Failed') : runs

/**
 * Declares what the pages of one function read. The fake reads `state` for each answer, so a test can change it
 * while a page is open.
 */
export const functionPages = (
  api: FakePoleApi,
  group: ReturnType<typeof resourceGroup>,
  state: {
    app: FunctionAppFixture
    releases: Release[]
    address?: string | null
    usage?: ReturnType<typeof usageBucket>[]
    deployment?: Record<string, unknown>
    connections?: unknown[]
    runs?: RunFixture[]
    deletion?: ResourceDeletionConnections
  },
) => {
  const root = `/api/v1/function-apps/${state.app.id}`
  api.on('GET', '/api/v1/function-apps', (request) => ({ body: page(request, [state.app]) }))
  api.on('GET', root, () => ({ body: functionDetails(state.app, state.releases, state.address) }))
  api.on('GET', `${root}/revisions`, () => ({ body: state.releases }))
  api.on('GET', `${root}/invocations`, ({ query }) => ({
    body: runsOf(state.runs ?? [], query.get('failedOnly')),
  }))
  // Commands name the function.
  api.on('GET', `/api/v1/function-apps/${state.app.name}/deletion`, () => ({
    body: state.deletion ?? { confirmation: null, visible: [], hiddenCount: 0 },
  }))
  api.on('GET', `${root}/usage`, () => ({
    body: { aggregatedThroughUtc: null, buckets: state.usage ?? [] },
  }))
  api.json('GET', '/api/v1/compute-profiles/available', [
    availableComputeProfile,
    largerComputeProfile,
  ])
  api.on('GET', '/api/v1/resource-deployments', () => ({
    body: [placement(state.app.id, group, state.deployment)],
  }))
  api.on('GET', '/api/v1/resource-groups', (request) => ({ body: page(request, [group]) }))
  api.json('GET', `/api/v1/resource-groups/${group.id}`, group)
  api.on('GET', `/api/v1/resource-groups/${group.id}/connections`, (request) => ({
    body: page(request, state.connections ?? []),
  }))
  api.json('GET', '/api/v1/audit-records/resource', auditPage([]))
  return { state, address: `/functions/${state.app.id}` }
}
