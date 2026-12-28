// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import type { ResourceDeploymentOperation as Operation } from './types'
import { deploymentStatus, isUnsettled, observedStatus, operationStatus } from './deploymentStatus'

type Phase = Operation['phase']

const placement = {
  status: 'Applied',
  desiredOperation: 'Apply' as 'Apply' | 'Delete',
  desiredGeneration: 2,
  observedGeneration: 2,
  failedAttempts: 0,
  retryable: false,
}
const status = (changes: Partial<typeof placement>) =>
  deploymentStatus({ ...placement, ...changes })

describe('deploymentStatus', () => {
  it.each([
    ['an applied configuration', {}, 'normal', 'Deployed', 'done'],
    ['a newer configuration', { desiredGeneration: 3 }, 'normal', 'Updating', 'info'],
    [
      'the work on a newer configuration',
      { status: 'Reconciling', desiredGeneration: 3 },
      'normal',
      'Updating',
      'info',
    ],
    ['a check of an unchanged deployment', { status: 'Reconciling' }, 'normal', 'Deployed', 'done'],
    ['its wait for a worker', { status: 'Pending' }, 'normal', 'Deployed', 'done'],
    [
      'the wait for the first runtime cell',
      { status: 'WaitingForRuntimeCell', observedGeneration: 0 },
      'normal',
      'Creating',
      'info',
    ],
    [
      'a first attempt, also after a change',
      { status: 'Reconciling', observedGeneration: 0, desiredGeneration: 3 },
      'normal',
      'Creating',
      'info',
    ],
    [
      'a deletion',
      { status: 'Deleting', desiredOperation: 'Delete', desiredGeneration: 3 },
      'normal',
      'Deleting',
      'info',
    ],
    [
      'a deletion requested during a change',
      { status: 'Reconciling', desiredOperation: 'Delete', desiredGeneration: 3 },
      'normal',
      'Deleting',
      'info',
    ],
    [
      'a deletion requested during the first attempt',
      { status: 'Reconciling', desiredOperation: 'Delete', observedGeneration: 0 },
      'normal',
      'Deleting',
      'info',
    ],
    [
      'a deleted deployment',
      { status: 'Deleted', desiredOperation: 'Delete' },
      'normal',
      'Deleted',
      'neutral',
    ],
    [
      'a deployment that has not started',
      { status: 'Prepared', observedGeneration: 0 },
      'normal',
      'Prepared',
      'neutral',
    ],
    [
      'a failure that vPole repeats',
      { status: 'Failed', failedAttempts: 1, retryable: true },
      'retrying',
      'Retrying',
      'info',
    ],
    [
      'the wait for a worker',
      { status: 'Pending', failedAttempts: 1 },
      'retrying',
      'Retrying',
      'info',
    ],
    [
      'the next attempt',
      { status: 'Reconciling', failedAttempts: 4 },
      'retrying',
      'Retrying',
      'info',
    ],
    [
      'many failures',
      { status: 'Reconciling', failedAttempts: 5 },
      'retrying',
      'Retrying',
      'warning',
    ],
    [
      'a deletion that vPole repeats',
      { status: 'DeleteFailed', failedAttempts: 5, retryable: true },
      'retrying',
      'Retrying',
      'warning',
    ],
    ['a final failure', { status: 'Failed', failedAttempts: 1 }, 'failed', 'Failed', 'danger'],
    [
      'a final failure after many attempts',
      { status: 'Failed', failedAttempts: 9 },
      'failed',
      'Failed',
      'danger',
    ],
    [
      'a final failure of a deletion',
      { status: 'DeleteFailed', failedAttempts: 1 },
      'failed',
      'Deletion failed',
      'danger',
    ],
  ] as const)('shows %s', (_, changes, kind, label, tone) => {
    expect(status(changes)).toEqual({ kind, label, tone })
  })
})

it('keeps reading a placement only while the server may still change it', () => {
  const unsettled = (changes: Partial<typeof placement>) =>
    isUnsettled({ ...placement, ...changes })
  for (const value of ['WaitingForRuntimeCell', 'Pending', 'Reconciling', 'Deleting'])
    expect(unsettled({ status: value })).toBe(true)
  for (const value of ['Prepared', 'Applied', 'Deleted'])
    expect(unsettled({ status: value })).toBe(false)
  for (const value of ['Failed', 'DeleteFailed']) {
    expect(unsettled({ status: value, failedAttempts: 1, retryable: true })).toBe(true)
    expect(unsettled({ status: value, failedAttempts: 1 })).toBe(false)
  }
})

it('names the operations in the words of their totals', () => {
  const operation = (phase: Phase, changes: Partial<typeof placement> = {}) =>
    operationStatus({
      phase,
      deployment: { placement: { ...placement, ...changes } } as Operation['deployment'],
    }).label
  expect(operation('Applied')).toBe('Deployed')
  expect(operation('Prepared', { status: 'Prepared', observedGeneration: 0 })).toBe('Waiting')
  expect(operation('Running', { status: 'Reconciling', observedGeneration: 1 })).toBe('Running')
  expect(operation('Failed', { status: 'Failed', failedAttempts: 1, retryable: true })).toBe(
    'Retrying',
  )
  expect(operation('Failed', { status: 'DeleteFailed', failedAttempts: 1 })).toBe('Failed')
})

describe('observedStatus', () => {
  const observed = (ready: boolean, ...pods: { ready: boolean; reasons: string[] }[]) =>
    ({ kind: 'Observed', ready, pods }) as Parameters<typeof observedStatus>[1]
  const label = (
    observation: Parameters<typeof observedStatus>[1],
    changes: Partial<typeof placement> = {},
  ) => observedStatus({ ...placement, ...changes }, observation).label

  it('adds what the pods do to a deployed configuration', () => {
    expect(label(observed(true, { ready: true, reasons: [] }))).toBe('Ready')
    expect(label(observed(false))).toBe('Starting')
    // A pod that starts, and a reason that the server does not know.
    for (const reason of [
      'WaitingForNetworkPolicy',
      'ContainerCreating',
      'PodInitializing',
      'ContainersNotReady',
      'Other',
    ])
      expect(label(observed(false, { ready: false, reasons: [reason] }))).toBe('Starting')
    for (const reason of ['CrashLoopBackOff', 'ImagePullBackOff', 'Unschedulable'])
      expect(label(observed(false, { ready: false, reasons: [reason] }))).toBe('Not ready')
    // A ready pod still reports why it restarted earlier.
    expect(label(observed(false, { ready: true, reasons: ['OOMKilled'] }))).toBe('Starting')
  })

  it('says nothing about pods without a current observation, or before the configuration is deployed', () => {
    const ready = observed(true, { ready: true, reasons: [] })
    expect(label(null)).toBe('Deployed')
    expect(label(ready, { status: 'Reconciling' })).toBe('Ready')
    expect(label(ready, { desiredGeneration: 3 })).toBe('Updating')
    expect(label(ready, { desiredOperation: 'Delete' })).toBe('Deleting')
    expect(label(ready, { status: 'Failed', failedAttempts: 1, retryable: true })).toBe('Retrying')
  })
})
