// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { releaseChanges, releaseState, releaseTitle } from './releaseModel'
import type { FunctionHandler, FunctionRelease, HttpTrigger, TimerTrigger } from './types'

const httpHandler = (name: string, trigger: Partial<HttpTrigger> = {}): FunctionHandler => ({
  name,
  maxConcurrencyPerInstance: 1,
  trigger: {
    type: 'http',
    triggerId: name,
    route: name,
    methods: ['POST'],
    exposure: 'Public',
    ...trigger,
  },
})
const timerHandler = (
  name: string,
  cron: string,
  trigger: Partial<TimerTrigger> = {},
): FunctionHandler => ({
  name,
  maxConcurrencyPerInstance: 1,
  trigger: {
    type: 'timer',
    triggerId: name,
    cron,
    timeZone: 'UTC',
    concurrencyPolicy: 'Forbid',
    misfirePolicy: 'Skip',
    scheduleVersion: 1,
    retry: { maxAttempts: 3, backoffSeconds: [30, 60] },
    ...trigger,
  },
})
const functionRelease = (
  id: string,
  revisionNumber: number,
  handlers: FunctionHandler[],
): FunctionRelease => ({
  id: `${id}-${revisionNumber}`,
  revisionNumber,
  createdAtUtc: '2026-12-29T03:00:00Z',
  status: { type: 'active', readyAtUtc: '2026-12-29T03:00:00Z' },
  spec: {
    image: {
      server: 'registry.example.com',
      name: 'shop/fn',
      tag: `1.${revisionNumber}.0`,
      digest: null,
      reference: `registry.example.com/shop/fn:1.${revisionNumber}.0`,
    },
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
  },
})

const report = timerHandler('report', '0 3 * * *')
const orders = httpHandler('orders')
/** Two releases that differ only in `changes`. */
const pair = (
  changes: Partial<FunctionRelease['spec']>,
  before: Partial<FunctionRelease['spec']> = {},
): [FunctionRelease, FunctionRelease] => {
  const old = functionRelease('fn', 1, [report, orders])
  const spec = { ...old.spec, ...before }
  return [
    { ...old, revisionNumber: 2, spec: { ...spec, ...changes } },
    { ...old, spec },
  ]
}
const { spec } = functionRelease('fn', 1, [report, orders])
const secret = { secretId: 'secret-1', secret: 'orders', key: 'PASSWORD' }

it.each<[string[], Partial<FunctionRelease['spec']>]>([
  [['image 2.0'], { image: { ...spec.image, tag: '2.0', reference: 'shop/fn:2.0' } }],
  [['image shop/other:1.1.0'], { image: { ...spec.image, name: 'shop/other' } }],
  [
    ['image 1.1.0 with a new digest'],
    { image: { ...spec.image, digest: 'sha256:1', reference: 'shop/fn@sha256:1' } },
  ],
  [['new handler mail'], { handlers: [report, orders, httpHandler('mail')] }],
  [['removed handler orders'], { handlers: [report] }],
  [['new schedule of report'], { handlers: [timerHandler('report', '0 4 * * *'), orders] }],
  [
    ['new rules for the runs of report'],
    { handlers: [timerHandler('report', '0 3 * * *', { concurrencyPolicy: 'Allow' }), orders] },
  ],
  [
    ['new route of orders', 'new methods of orders', 'handler orders is now internal'],
    {
      handlers: [
        report,
        httpHandler('orders', { route: 'v2', methods: ['GET'], exposure: 'Internal' }),
      ],
    },
  ],
  [['HTTP calls start report now'], { handlers: [httpHandler('report'), orders] }],
  [['0 to 9 instances instead of 0 to 5'], { scaling: { ...spec.scaling, maxInstances: 9 } }],
  [
    ['new CPU and memory'],
    { resources: { ...spec.resources, limits: { cpuMillis: 900, memoryMi: 512 } } },
  ],
  [['access to the internet'], { internetAccess: true }],
  [['the same configuration again'], {}],
  [['other settings'], { runtimeProtocolVersion: '2.0' } as object],
  [
    ['image 2.0', 'new rules for scaling', 'other settings'],
    {
      image: { ...spec.image, tag: '2.0' },
      scaling: { ...spec.scaling, activationTimeoutSeconds: 60, scaleDownDelaySeconds: 5 },
      runtimeProtocolVersion: '2.0',
    } as object,
  ],
  [
    // The server gives new IDs to a trigger that a failed release had removed.
    ['the same configuration again'],
    {
      handlers: [
        timerHandler('report', '0 3 * * *', { triggerId: 'new', scheduleVersion: 2 }),
        orders,
      ],
    },
  ],
])('names %j', (phrases, changes) => {
  expect(releaseChanges(...pair(changes))).toEqual(phrases)
})

it('names variables but never their values', () => {
  const [release, previous] = pair(
    {
      configuration: {
        environmentVariables: { LEVEL: 'private-new', ADDED: 'private-added' },
        secretReferences: { MOVED: secret },
      },
    },
    {
      configuration: {
        environmentVariables: { LEVEL: 'private-old', MOVED: 'private-moved', GONE: 'private' },
        secretReferences: {},
      },
    },
  )
  expect(releaseChanges(release, previous)).toEqual([
    'changed variable LEVEL',
    'new variable ADDED',
    'changed variable MOVED',
    'removed variable GONE',
  ])
  expect(releaseTitle(release, previous)).toBe(
    'Changed variable LEVEL, new variable ADDED and 2 more changes',
  )
})

it('does not take another order of the keys for a change', () => {
  const [release, previous] = pair({
    resources: {
      limits: { memoryMi: 512, cpuMillis: 500 },
      requests: { memoryMi: 128, cpuMillis: 100 },
    },
  })
  expect(releaseChanges(release, previous)).toEqual(['the same configuration again'])
})

it('says that a release is the first only when it is', () => {
  expect(releaseTitle(functionRelease('fn', 1, [report]))).toBe('First release')
  expect(releaseTitle(functionRelease('fn', 7, [report]))).toBe('Image 1.7.0')
})

it('counts the failed checks of a release that starts', () => {
  expect(releaseState({ type: 'provisioning', startFailures: null })).toEqual({
    label: 'Starting',
    tone: 'info',
  })
  expect(
    releaseState({
      type: 'provisioning',
      startFailures: {
        count: 2,
        lastFailedAtUtc: '2026-12-29T03:00:00Z',
        lastFailure: { code: 'readiness', message: 'No answer.', reason: null },
      },
    }),
  ).toMatchObject({ label: 'Retrying', detail: 'Check 2 of 3 failed. vPole tries again.' })
})

it('does not take another order of the same methods for a change', () => {
  const [now, before] = pair(
    { handlers: [httpHandler('orders', { methods: ['GET', 'POST'] })] },
    { handlers: [httpHandler('orders', { methods: ['POST', 'GET'] })] },
  )
  expect(releaseChanges(now, before)).toEqual(['the same configuration again'])
})

it('calls a release live only while the function serves', () => {
  const status = { type: 'active', readyAtUtc: '2026-12-29T03:00:00Z' } as const
  expect(releaseState(status).label).toBe('Live')
  expect(releaseState(status, false).label).toBe('Not live')
})
