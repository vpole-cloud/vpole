// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { readyCluster, unreachableCluster } from '../../test/platformCluster'
import {
  addressesInput,
  addressesOf,
  clusterUpdate,
  describeAddresses,
  describeApplications,
  describeCheck,
  describeConnection,
  describeIsolation,
  describeNetworkPolicyPermissions,
  describePermissions,
  describeStorage,
  isolationInput,
  readLabels,
  restartsApplications,
  storedAnswer,
  type IsolationAnswer,
} from './model'
import type { Cluster } from './types'

const policy = (values: Partial<Cluster['networkPolicy']>): Cluster => ({
  ...readyCluster,
  networkPolicy: { ...readyCluster.networkPolicy, ...values },
})
const unanswered = policy({
  enforcement: 'Unknown',
  readiness: 'EnforcementRequired',
  reason: 'EnforcementNotEstablished',
})

const unansweredStart = {
  ...unanswered,
  networkPolicy: { ...unanswered.networkPolicy, enforcedFromPodStart: true },
}
const firstConnection = { ...unanswered, connection: { ...unanswered.connection, version: 1 } }

describe('a change of the cluster', () => {
  it('changes only what it names, and sends no field that the API refuses', () => {
    expect(clusterUpdate(readyCluster, { acceptsWorkloads: false })).toEqual({
      displayName: 'Primary cluster',
      enabled: true,
      acceptsWorkloads: false,
      workloadConfiguration: readyCluster.workloadConfiguration,
      revision: 5,
    })
    const draft = {
      ...addressesOf(readyCluster),
      source: 'Cidr' as const,
      cidr: ' 203.0.113.0/24 ',
    }
    const { ingress, networkSources } = clusterUpdate(readyCluster, {
      addresses: addressesInput(draft)!,
    }).workloadConfiguration
    expect(ingress).toEqual(readyCluster.workloadConfiguration.ingress)
    expect(networkSources.entries).toEqual({
      ...readyCluster.workloadConfiguration.networkSources.entries,
      'public-ingress': { kind: 'Cidr', cidr: '203.0.113.0/24' },
    })
  })
})

describe('the last check', () => {
  const now = new Date(2026, 11, 31, 15, 0).getTime()
  const at = (day: number, hour: number) => new Date(2026, 11, day, hour, 2).toISOString()

  it('always stands with its time', () => {
    const health = { ...readyCluster.health, lastCheckedAtUtc: at(31, 14) }
    expect(describeCheck({ ...readyCluster, health }, now)).toMatchObject({
      badge: 'Last check passed',
      text: expect.stringMatching(/^Kubernetes 1\.34, checked today at .*02/) as string,
    })
  })

  it('names the last one that passed, and no version that is not known', () => {
    const health = {
      ...unreachableCluster.health,
      lastCheckedAtUtc: at(31, 14),
      lastHealthyAtUtc: at(30, 18),
    }
    expect(describeCheck({ ...unreachableCluster, health }, now)).toMatchObject({
      badge: 'Last check failed',
      text: expect.stringMatching(
        /^Checked today at .*\. The last check that passed was yesterday at /,
      ) as string,
    })
  })

  it('explains each failure, and shows the text of the server for a code it does not know', () => {
    expect(describeConnection(unreachableCluster).text).toContain('did not answer in time')
    const unknown = { ...unreachableCluster.health, failureCode: 'New', failureMessage: 'Because.' }
    expect(describeConnection({ ...unreachableCluster, health: unknown }).text).toBe('Because.')
  })
})

describe('the rows', () => {
  it('say what the server does after a check that did not reach the cluster', () => {
    expect(describeApplications(unreachableCluster)).toEqual({
      state: 'attention',
      text: 'Paused until a check passes, and changes to existing applications wait. What already runs keeps running.',
    })
    expect(describeIsolation(unreachableCluster).text).toContain('Confirmed')
    expect(describePermissions(false, unreachableCluster.capabilities.namespace)).toBe('Not known')
  })

  it('name a missing permission that only the check knows', () => {
    expect(describeNetworkPolicyPermissions(readyCluster)).toBe('Complete')
    expect(
      describeNetworkPolicyPermissions({
        ...readyCluster,
        health: {
          ...readyCluster.health,
          status: 'Degraded',
          failureCode: 'InsufficientNetworkPolicyPermissions',
        },
      }),
    ).toBe('Missing: list')
  })

  it('follow the server when it keeps the permissions of an earlier check', () => {
    const cluster = { ...unreachableCluster, ...policy({}), health: unreachableCluster.health }
    expect(describeApplications(cluster).state).toBe('ok')
  })

  it('name each cause that keeps applications from starting', () => {
    expect(describeApplications({ ...readyCluster, enabled: false }).text).toContain('turned off')
    expect(describeApplications({ ...readyCluster, acceptsWorkloads: false }).text).toBe(
      'Paused. What already runs keeps running.',
    )
    expect(describeApplications(unanswered).text).toContain(
      'until the network isolation is settled',
    )
    expect(
      describeApplications(
        policy({ readiness: 'EnforcementRequired', reason: 'WriterPermissionsMissing' }),
      ).text,
    ).toContain('until the credentials have the missing permissions')
    expect(describeIsolation(unanswered).text).toContain('Nobody has confirmed')
  })

  it('call public addresses set up only when the server does', () => {
    expect(describeAddresses(readyCluster).state).toBe('ok')
    const { ingress, networkDestinations } = readyCluster.workloadConfiguration
    const without = (configuration: Partial<Cluster['workloadConfiguration']>) =>
      describeAddresses({
        ...readyCluster,
        workloadConfiguration: { ...readyCluster.workloadConfiguration, ...configuration },
      })
    expect(without({ ingress: null }).text).toContain('Not set up')
    expect(without({ networkSources: { entries: {} }, networkDestinations }).text).toContain(
      'not complete',
    )
    expect(without({ ingress: { ...ingress!, publicBaseDomain: null } }).state).toBe('open')
  })

  it('count the storage classes with a profile', () => {
    expect(describeStorage(['a', 'b', 'c'], ['a', 'c', 'gone']).text).toBe(
      '2 of 3 storage classes have a profile',
    )
    expect(describeStorage(['a'], ['a']).text).toBe('1 of 1 storage class has a profile')
    expect(describeStorage(['a'], []).state).toBe('attention')
    expect(describeStorage([], []).state).toBe('attention')
  })
})

describe('the answer about network policies', () => {
  it('is empty until somebody gave one', () => {
    expect(storedAnswer(unanswered)).toBe('')
    expect(storedAnswer(readyCluster)).toBe('yes')
    expect(storedAnswer(policy({ enforcement: 'Unsupported' }))).toBe('no')
    expect(storedAnswer(policy({ enforcement: 'Unsupported', overrideEnabled: true }))).toBe(
      'allow',
    )
  })

  it('keeps the stored second answer unless it is asked', () => {
    expect(isolationInput('yes', true, 5)).toEqual({
      enforcement: 'Supported',
      allowIsolationNotEnforced: false,
      enforcedFromPodStart: true,
      revision: 5,
    })
    expect(isolationInput('allow', true, 5)).toMatchObject({
      enforcement: 'Unsupported',
      allowIsolationNotEnforced: true,
      enforcedFromPodStart: null,
    })
    expect(isolationInput('no', false, 5)).toMatchObject({ allowIsolationNotEnforced: false })
  })

  it.each<[string, Cluster, IsolationAnswer, boolean, boolean | 'maybe']>([
    ['the same answers', readyCluster, 'yes', false, false],
    ['no more wait', readyCluster, 'yes', true, true],
    ['the wait ends with the isolation', readyCluster, 'allow', false, true],
    ['nothing may start', readyCluster, 'no', false, false],
    ['the first answer', firstConnection, 'yes', false, false],
    ['the first answer without the wait', firstConnection, 'yes', true, false],
    ['new credentials', unanswered, 'yes', false, 'maybe'],
    ['new credentials without isolation', unanswered, 'allow', false, 'maybe'],
    ['new credentials and nothing may start', unanswered, 'no', false, false],
    ['new credentials after a start without the wait', unansweredStart, 'yes', true, false],
    ['new credentials and a wait again', unansweredStart, 'yes', false, true],
    ['new credentials and still no wait', unansweredStart, 'allow', false, false],
  ])('says whether applications restart: %s', (_, cluster, answer, fromStart, restarts) => {
    expect(restartsApplications(cluster, answer, fromStart)).toBe(restarts)
  })
})

describe('the public addresses', () => {
  it('read labels line by line and refuse what is none', () => {
    expect(readLabels(' a=1 \n\n b/c = x=y ')).toEqual({ a: '1', 'b/c': 'x=y' })
    for (const text of ['', 'a', '=1', 'a=1\na=2']) expect(readLabels(text)).toBeNull()
  })

  it('are complete only with every value', () => {
    const draft = addressesOf(readyCluster)
    expect(addressesInput(draft)).toEqual({
      ingress: readyCluster.workloadConfiguration.ingress,
      source: readyCluster.workloadConfiguration.networkSources.entries['public-ingress'],
    })
    for (const name of ['baseDomain', 'ingressClass', 'issuer', 'namespace', 'labels'] as const)
      expect(addressesInput({ ...draft, [name]: ' ' })).toBeNull()
  })
})
