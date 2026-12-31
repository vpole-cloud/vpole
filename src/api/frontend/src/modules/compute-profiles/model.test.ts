// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it, test } from 'vitest'
import { computeProfile, specialComputeProfile } from '../../test/computeProfile'
import { readyCluster, unreachableCluster } from '../../test/platformCluster'
import {
  canCreate,
  creationInput,
  creationObstacle,
  describeCopied,
  describeDeleted,
  describeSize,
  describeTypes,
  describeUsage,
  lessThanReserved,
  newProfileDraft,
  policyOf,
  technicalNameFrom,
  technicalNameOf,
  withoutStored,
} from './model'

const size = (cpu: [number, number], memory: [number, number]) => ({
  requests: { cpuMillis: cpu[0], memoryMi: memory[0] },
  limits: { cpuMillis: cpu[1], memoryMi: memory[1] },
})

test('a size reads as a sentence on its page and as a range in the list', () => {
  expect(describeSize(size([500, 1000], [512, 1024]))).toEqual({
    cpu: '0.5 cores reserved, 1 core maximum',
    memory: '512 MiB reserved, 1 GiB maximum',
    cpuRange: '0.5 to 1 core',
    memoryRange: '512 MiB to 1 GiB',
  })
  expect(describeSize(size([2000, 2000], [1536, 4096]))).toMatchObject({
    cpuRange: '2 cores',
    memoryRange: '1.5 to 4 GiB',
  })
  // Not a round part of a GiB, so it stays exact.
  expect(describeSize(size([1, 1], [1100, 1100])).memoryRange).toBe('1100 MiB')
})

test('the types keep the order of the menu, and an unknown one keeps its ID', () => {
  expect(describeTypes(computeProfile.allowedResourceTypes)).toBe('Everything')
  expect(describeTypes(['pole/postgresql', 'pole/function-app'])).toBe('Functions, PostgreSQL')
  expect(describeTypes(['pole/redis', 'pole/other'])).toBe('Redis, pole/other')
})

it.each([
  [0, 0, 0, 'Nothing uses it.', ''],
  [1, 1, 0, '1 resource in 1 tenant uses it.', ''],
  [
    1,
    1,
    1,
    '1 resource in 1 tenant uses it.',
    'It is deleted but still kept. It stops using the profile when vPole erases it.',
  ],
  [
    12,
    3,
    1,
    '12 resources in 3 tenants use it.',
    '1 of them is deleted but still kept. It stops using the profile when vPole erases it.',
  ],
  [
    12,
    3,
    2,
    '12 resources in 3 tenants use it.',
    '2 of them are deleted but still kept. They stop using the profile when vPole erases them.',
  ],
])('%i resources in %i tenants, %i deleted', (resources, tenants, deletedResources, uses, kept) => {
  const usage = { resources, tenants, deletedResources }
  expect(describeUsage(usage)).toBe(uses)
  expect(describeDeleted(usage)).toBe(kept)
})

describe('an update', () => {
  it('sends every stored value that the reader did not change', () => {
    const { resources, architecture, extendedResources, technicalName, ...rest } = computeProfile
    const policy = policyOf(computeProfile, { displayName: 'Basic' })
    expect(policy).toEqual({
      displayName: 'Basic',
      description: rest.description,
      allowedResourceTypes: rest.allowedResourceTypes,
      tenantAccess: rest.tenantAccess,
      targetMappings: rest.targetMappings,
      isEnabled: true,
      isDefault: true,
    })
    // The server refuses a body that names a fixed value.
    for (const fixed of Object.keys({ resources, architecture, extendedResources, technicalName }))
      expect(policy).not.toHaveProperty(fixed)
  })

  it('counts only what differs, and not the order of the types', () => {
    expect(
      withoutStored(computeProfile, {
        displayName: 'Standard',
        isEnabled: false,
        allowedResourceTypes: [...computeProfile.allowedResourceTypes].reverse(),
      }),
    ).toEqual({ isEnabled: false })
  })
})

describe('a new profile', () => {
  const complete = {
    ...newProfileDraft(),
    displayName: ' Größe 2 XL ',
    cpuReserved: '0.29',
    cpuMaximum: '1',
    memoryReserved: '256',
    memoryMaximum: '512',
  }

  it('names itself after its name until the technical name is changed', () => {
    expect(technicalNameFrom('Größe 2 XL!')).toBe('gro-e-2-xl')
    expect(technicalNameFrom('2 cores')).toBe('cores')
    expect(technicalNameFrom('a'.repeat(62) + ' b')).toBe('a'.repeat(62))
    expect(technicalNameOf({ ...complete, technicalName: 'own' })).toBe('own')
  })

  it('needs every amount, a type and a maximum that is not below the reserved amount', () => {
    expect(canCreate(newProfileDraft())).toBe(false)
    expect(canCreate(complete)).toBe(true)
    expect(canCreate({ ...complete, cpuReserved: '0' })).toBe(false)
    expect(canCreate({ ...complete, allowedResourceTypes: [] })).toBe(false)
    // As numbers: "1024" is a smaller text than "512".
    expect(lessThanReserved({ ...complete, memoryReserved: '512', memoryMaximum: '1024' })).toEqual(
      { cpu: false, memory: false },
    )
    expect(canCreate({ ...complete, cpuMaximum: '0.2' })).toBe(false)
  })

  it('goes to the one cluster, for all tenants', () => {
    expect(creationInput(complete, 'target-1')).toEqual({
      technicalName: 'gro-e-2-xl',
      displayName: 'Größe 2 XL',
      description: '',
      resources: size([290, 1000], [256, 512]),
      architecture: 'Any',
      extendedResources: [],
      allowedResourceTypes: expect.arrayContaining(computeProfile.allowedResourceTypes),
      tenantAccess: { kind: 'all-tenants', tenantIds: [] },
      targetMappings: computeProfile.targetMappings,
      isEnabled: true,
      isDefault: false,
    })
  })

  it('keeps everything that the form does not edit from the copied profile', () => {
    const draft = newProfileDraft(specialComputeProfile)
    expect(draft).toMatchObject({ displayName: '', cpuReserved: '0.25', memoryMaximum: '1024' })
    const { architecture, extendedResources, tenantAccess, targetMappings } = specialComputeProfile
    expect(creationInput(draft, 'target-1', specialComputeProfile)).toMatchObject({
      architecture,
      extendedResources,
      tenantAccess,
      targetMappings,
      isDefault: false,
    })
    expect(describeCopied(specialComputeProfile)).toBe(
      'Also the same as in “Special”: the processor (ARM64), 2 × example.com/gpu, the rules that choose the nodes.',
    )
    expect(describeCopied(computeProfile)).toBe('')
  })
})

describe('what stops the creation', () => {
  const page = (...targets: Parameters<typeof creationObstacle>[0]) =>
    creationObstacle(targets)?.action?.view
  const policy = (values: Partial<typeof readyCluster.networkPolicy>) => ({
    ...readyCluster,
    networkPolicy: { ...readyCluster.networkPolicy, ...values },
  })
  const ready = readyCluster

  it('is nothing for a cluster that takes workloads, also with the accepted risk', () => {
    expect(creationObstacle([ready])).toBeNull()
    expect(creationObstacle([policy({ readiness: 'IsolationNotEnforced' })])).toBeNull()
  })

  it('is named with the page that removes it', () => {
    expect(page()).toBe('cluster-connect')
    expect(page({ ...ready, acceptsWorkloads: false })).toBe('cluster')
    expect(page({ ...ready, enabled: false })).toBe('cluster')
    expect(page(policy({ readiness: 'EnforcementRequired', enforcement: 'Unknown' }))).toBe(
      'cluster-network-isolation',
    )
    expect(
      page(policy({ readiness: 'EnforcementRequired', reason: 'WriterPermissionsMissing' })),
    ).toBe('cluster-credentials')
    expect(creationObstacle([ready, ready])).toMatchObject({
      text: expect.stringContaining('more than one cluster') as string,
    })
    expect(page(ready, ready)).toBeUndefined()
  })

  it('does not blame the credentials when a failed check hides what they allow', () => {
    const obstacle = creationObstacle([unreachableCluster])
    expect(obstacle?.text).toContain('The last check of the cluster failed')
    expect(obstacle?.action?.view).toBe('cluster')
  })
})
