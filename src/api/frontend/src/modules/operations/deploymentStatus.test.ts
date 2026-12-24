// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { deploymentStatus, isUnsettled } from './deploymentStatus'

const placement = {
  status: 'Applied',
  desiredGeneration: 2,
  observedGeneration: 2,
  failureCode: null as string | null,
  failedAttempts: 0,
  retryable: false,
}
const status = (changes: Partial<typeof placement>) =>
  deploymentStatus({ ...placement, ...changes })

describe('deploymentStatus', () => {
  it.each([
    ['an applied configuration', {}, 'normal', 'Applied', 'success'],
    ['a newer configuration', { desiredGeneration: 3 }, 'normal', 'Applied', 'info'],
    ['a first attempt', { status: 'Reconciling' }, 'normal', 'Reconciling', 'info'],
    [
      'a failure that Pole repeats',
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
      'a deletion that Pole repeats',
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
  ])('shows %s', (_, changes, kind, label, tone) => {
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
