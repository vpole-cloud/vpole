// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { failureText } from './model'
import { startReason } from './startReasons'

const published = [
  'ImageRunsAsRoot',
  'ImageUserNotNumeric',
  'InvalidImageName',
  'ErrImagePull',
  'ImagePullBackOff',
  'CreateContainerConfigError',
  'CreateContainerError',
  'RunContainerError',
  'OOMKilled',
  'CrashLoopBackOff',
  'Error',
  'Completed',
  'Unschedulable',
  'WaitingForNetworkPolicy',
  'ContainerCreating',
  'PodInitializing',
]

it.each(published)('explains %s for a release that vPole has stopped', (reason) => {
  const text = startReason(reason)
  expect(text).toMatch(/\.$/)
  expect(text).not.toContain(reason)
  expect(text).not.toMatch(/keeps trying|\blogs\b/)
})

it.each(['ImageRunsAsRoot', 'ImageUserNotNumeric'])(
  'explains %s without the User ID, which a function does not have',
  (reason) => {
    expect(startReason(reason)).toContain('numeric')
    expect(startReason(reason)).toContain('USER 1000')
    expect(startReason(reason)).not.toMatch(/User ID|web service/i)
  },
)

it('says nothing without a reason that it knows', () => {
  for (const reason of [null, '', 'Other', 'constructor'])
    expect(startReason(reason)).toBeUndefined()
})

it('prefers the reason to the step that failed', () => {
  const failure = { code: 'activation', message: 'Too late.' }
  expect(failureText({ ...failure, reason: 'OOMKilled' })).toMatch(/more memory/)
  expect(failureText({ ...failure, reason: null })).toBe('The release could not become live.')
})
