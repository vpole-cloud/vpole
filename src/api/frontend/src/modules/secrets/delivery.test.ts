// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { deliveryText, keepFailures, secretStatus, secretUsers, userKeys } from './delivery'
import type { SecretProjection, SecretUsage } from './types'

const usage = (deployments: string[], binding: Partial<SecretUsage['binding']> = {}) =>
  ({
    binding: {
      id: 'binding',
      consumerType: 'pole/web-service',
      consumerId: 'checkout',
      usage: 'Runtime',
      allDeployments: true,
      deploymentIds: [],
      keyMappings: {},
      ...binding,
    },
    affectedDeploymentIds: deployments,
  }) as SecretUsage
const projection = (changes: Partial<SecretProjection> = {}): SecretProjection => ({
  resourceDeploymentId: 'a',
  bindingId: 'binding',
  deploymentTargetId: 'target',
  desiredVersion: 3,
  appliedVersion: 3,
  health: 'Ready',
  lastAttemptAtUtc: null,
  failureCode: null,
  ...changes,
})
const failed = (failureCode: string, appliedVersion: number | null = 2) =>
  projection({ health: 'Failed', failureCode, appliedVersion })
const complete = { missingValueKeys: [] }
const statusOf = (projections: SecretProjection[], deployments = ['a']) =>
  secretStatus(complete, secretUsers([usage(deployments)], projections, 3).users).label
const textOf = (item: SecretProjection, name?: string) =>
  deliveryText(secretUsers([usage(['a'])], [item], 3).users[0].deliveries[0], 3, name)

describe('the status of a secret', () => {
  it.each([
    'TargetDisabled',
    'OwnershipConflict',
    'RequestRejected',
    'DecryptionUnavailable',
    'VersionUnavailable',
    'SomethingNew',
    'constructor',
  ])('calls %s a failed delivery', (code) => {
    expect(statusOf([failed(code)])).toBe('Delivery failed')
  })

  it.each(['TransportUnavailable', 'TargetUnavailable', 'NamespaceUnavailable'])(
    'expects %s to pass by itself',
    (code) => expect(statusOf([failed(code)])).toBe('Retrying'),
  )

  it.each(['ConcurrentWrite', 'DesiredStateChanged'])('takes %s for an ordinary race', (code) => {
    expect(statusOf([failed(code)])).toBe('Delivering')
  })

  it('says which values are missing before anything else', () => {
    expect(statusOf([failed('SecretValuesMissing')])).toBe('Values missing')
    const { users } = secretUsers([usage(['a'])], [failed('TargetDisabled')], 3)
    expect(secretStatus({ missingValueKeys: ['password'] }, users).label).toBe('Values missing')
    expect(secretStatus({ missingValueKeys: ['password'] }, null).label).toBe('Values missing')
  })

  it('is delivered only when every deployment has the current version', () => {
    const other = projection({ resourceDeploymentId: 'b' })
    expect(statusOf([projection(), other], ['a', 'b'])).toBe('Delivered')
    expect(statusOf([projection()], ['a', 'b'])).toBe('Delivering')
    expect(statusOf([projection({ desiredVersion: 2, appliedVersion: 2 })])).toBe('Delivering')
    expect(
      statusOf([projection(), { ...failed('X'), resourceDeploymentId: 'b' }], ['a', 'b']),
    ).toBe('Delivery failed')
  })

  it('stays delivered while the server checks an unchanged copy', () => {
    expect(statusOf([projection({ health: 'Pending' })])).toBe('Delivered')
    expect(statusOf([projection({ health: 'Pending', appliedVersion: 2 })])).toBe('Delivering')
  })

  it('does not judge the current version by a failure of an older one', () => {
    expect(statusOf([{ ...failed('TargetDisabled', 1), desiredVersion: 2 }])).toBe('Delivering')
  })

  it('tells use without a delivery, no use and unknown use apart', () => {
    expect(statusOf([], [])).toBe('In use')
    expect(secretStatus(complete, []).label).toBe('Not used')
    expect(secretStatus(complete, null).label).toBe('Delivery unknown')
    const { users } = secretUsers([usage(['a'], { usage: 'Bootstrap' })], [], 3)
    expect(secretStatus(complete, users).label).toBe('In use')
  })
})

it('separates copies that no resource uses from deliveries', () => {
  const { users, leftovers } = secretUsers(
    [usage(['a'])],
    [
      projection(),
      projection({ resourceDeploymentId: 'old', health: 'Pending' }),
      projection({ resourceDeploymentId: 'gone', health: 'Deleted' }),
    ],
    3,
  )
  expect(users[0].state).toBe('delivered')
  expect(leftovers.map((item) => item.resourceDeploymentId)).toEqual(['old'])
})

describe('a repeated attempt', () => {
  const pending = projection({ health: 'Pending', appliedVersion: 2 })

  it('keeps the failure that the page has already shown for the same version', () => {
    const [kept] = keepFailures([failed('TransportUnavailable')], [pending])
    expect(kept).toMatchObject({ health: 'Failed', failureCode: 'TransportUnavailable' })
    expect(keepFailures([kept], [pending])[0].health).toBe('Failed')
  })

  it.each([
    ['another version', { ...failed('TransportUnavailable'), desiredVersion: 2 }],
    ['another deployment', { ...failed('TransportUnavailable'), resourceDeploymentId: 'b' }],
    ['a race', failed('ConcurrentWrite')],
    ['a success', projection()],
  ])('forgets %s', (_, before) => {
    expect(keepFailures([before], [pending])).toEqual([pending])
  })

  it('takes over every settled answer', () => {
    expect(keepFailures([failed('TransportUnavailable')], [projection()])).toEqual([projection()])
  })
})

it('explains a delivery with the version that the resource has', () => {
  expect(textOf(projection())).toBe('Version 3')
  expect(textOf(projection({ health: 'Pending', appliedVersion: 2 }))).toBe(
    'Version 3 is on its way. It has version 2.',
  )
  expect(textOf(projection({ health: 'Pending', appliedVersion: null }))).toBe(
    'Version 3 is on its way.',
  )
  expect(textOf(failed('TransportUnavailable'), 'checkout')).toBe(
    'checkout did not get version 3. The cluster could not be reached (TransportUnavailable). It still has version 2.',
  )
  expect(textOf(failed('TargetDisabled', null))).toBe(
    'It did not get version 3. The deployment target is disabled (TargetDisabled).',
  )
  expect(textOf(failed('TargetDisabled', 3))).toBe(
    'The last check failed. The deployment target is disabled (TargetDisabled).',
  )
  expect(textOf(failed('SomethingNew', null))).toBe('It did not get version 3. SomethingNew.')
})

it('names the keys that a resource gets', () => {
  const user = (keyMappings: Record<string, string>) =>
    secretUsers([usage([], { keyMappings })], [], 3).users[0]
  expect(userKeys(user({}))).toBe('All keys')
  expect(userKeys(user({ password: 'APP_PASSWORD', user: 'user' }))).toBe(
    'password as APP_PASSWORD, user',
  )
})
