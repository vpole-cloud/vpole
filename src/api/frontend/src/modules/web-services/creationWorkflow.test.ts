// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import type { NewWebService } from './api'
import { creationCommand, creationReducer } from './creationWorkflow'
import { blankService } from './newService'

const input = (): NewWebService => ({
  name: 'application',
  resourceGroup: 'Applications',
  placement: { isolationScope: 'default', computeProfile: 'small' },
  replicas: 1,
  exposure: 'Private',
  spec: blankService('git').spec,
})
const source = () => ({
  repository: {
    connectionId: 'account',
    repositoryId: 'repo',
    fullName: 'team/app',
    branch: 'main',
    technicalName: 'app',
  },
  technicalName: 'application-build',
  dockerfile: 'FROM scratch',
})

it('captures the intended service and Dockerfile before any accepted writes', () => {
  const service = input()
  const code = source()
  const command = creationCommand(service, 'group', 'git', code)
  code.dockerfile = 'FROM changed-after-submission'
  code.repository.branch = 'changed-after-submission'
  service.name = 'changed-after-submission'
  expect(command.input.name).toBe('application')
  expect(command.mode === 'git' && command.source).toEqual(source())
})

it('rejects a missing Dockerfile and an invalid technical name before creating any resource', () => {
  const git = (change: object) => () =>
    creationCommand(input(), 'group', 'git', { ...source(), ...change })
  expect(() => creationCommand(input(), 'group', 'git')).toThrow('Select a repository')
  expect(git({ technicalName: 'Invalid Name' })).toThrow('technical name')
  expect(git({ repository: { ...source().repository, technicalName: 'Invalid' } })).toThrow(
    'technical name',
  )
  expect(git({ dockerfile: ' ' })).toThrow('Dockerfile')
})

it('goes back to the form only while no service can exist', () => {
  const command = creationCommand(input(), 'group', 'git', source())
  const failed = (event: object) =>
    creationReducer(
      { kind: 'creating', command },
      { type: 'failed', command, phase: 'creating', accepted: {}, error: 'reason', ...event },
    ).kind
  expect(failed({ phase: 'connecting' })).toBe('editing')
  expect(failed({ rejected: true })).toBe('editing')
  // Without an answer nobody knows if the service exists.
  expect(failed({})).toBe('recoverable-failure')
  expect(failed({ phase: 'configuring', rejected: true, accepted: { serviceId: 'service' } })).toBe(
    'recoverable-failure',
  )
})
