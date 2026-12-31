// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import type {
  ObservedWorkloadPod,
  ResourcePlacement,
  WorkloadObservation,
} from '../operations/types'
import {
  changeSteps,
  changeTitle,
  duration,
  earlierReleases,
  instanceProblems,
  isLive,
  webAddress,
  type RolloutNow,
} from './changeModel'
import type { ChangeBuild, ChangeRelease, WebServiceChange } from './changeTypes'

type Observed = Extract<WorkloadObservation, { kind: 'Observed' }>

const build = (values: Partial<ChangeBuild> = {}): ChangeBuild => ({
  id: 'build-1',
  sourceRepositoryId: 'repository-1',
  branch: 'main',
  progress: 'Built',
  phase: null,
  createdAtUtc: '2026-12-26T10:00:00Z',
  startedAtUtc: '2026-12-26T10:00:10Z',
  finishedAtUtc: '2026-12-26T10:01:22Z',
  ...values,
})
const release = (values: Partial<ChangeRelease> = {}): ChangeRelease => ({
  id: 'release-14',
  revision: 14,
  outcome: 'Succeeded',
  isCurrent: false,
  requestedAtUtc: '2026-12-26T10:01:30Z',
  completedAtUtc: '2026-12-26T10:01:40Z',
  image: { server: 'registry.example.com', name: 'checkout', tag: '4f1c9ab', digest: null },
  changes: null,
  rollback: 'Available',
  ...values,
})
const change = (values: Partial<WebServiceChange> = {}): WebServiceChange => ({
  id: 'build-1',
  action: 'SourceBuild',
  occurredAtUtc: '2026-12-26T10:01:30Z',
  actor: null,
  commit: { sha: '4f1c9ab0123', title: 'Show delivery dates' },
  stoppedAt: null,
  failure: null,
  build: build(),
  release: release(),
  ...values,
})
const pod = (values: Partial<ObservedWorkloadPod> = {}): ObservedWorkloadPod => ({
  name: 'checkout-1',
  phase: 'Running',
  ready: true,
  currentGeneration: true,
  restartCount: 0,
  reasons: [],
  releaseId: 'release-14',
  ...values,
})
const observed = (pods: ObservedWorkloadPod[], values: Partial<Observed> = {}) =>
  ({
    kind: 'Observed',
    ready: false,
    desiredReplicas: 2,
    podsTruncated: false,
    pods,
    ...values,
  }) as Observed
const placement = (values: Partial<ResourcePlacement> = {}) =>
  ({
    status: 'Applied',
    desiredOperation: 'Apply',
    desiredGeneration: 14,
    observedGeneration: 14,
    failedAttempts: 0,
    retryable: false,
    ...values,
  }) as ResourcePlacement
const unknown: RolloutNow = { revision: 14, placement: null, observed: null }
const words = (value: WebServiceChange, now = unknown, buildsIncluded = true) =>
  changeSteps(value, buildsIncluded, now).map(({ state, detail }) => `${state}: ${detail}`)

describe('the title of a change', () => {
  it('is the commit, or its short ID while the message is not known', () => {
    expect(changeTitle(change())).toBe('Show delivery dates')
    expect(changeTitle(change({ commit: { sha: '4f1c9ab0123', title: null } }))).toBe(
      'Commit 4f1c9ab',
    )
  })

  it('says what an update changed, in the words of Activity', () => {
    const update = (changes: ChangeRelease['changes']) =>
      changeTitle(
        change({ action: 'Update', commit: null, build: null, release: release({ changes }) }),
      )
    const instances = { field: 'replicas', values: { before: '1', after: '2' } }
    expect(update([instances])).toBe('Change instances from 1 to 2')
    expect(update([instances, { field: 'probes', values: null }])).toBe(
      'Change instances from 1 to 2, and 1 more',
    )
    expect(update([{ field: 'environmentVariables', values: null }])).toMatch(/^Change \S/)
    expect(['command', 'args', 'userId'].map((field) => update([{ field, values: null }]))).toEqual(
      ['Change command', 'Change arguments', 'Change user ID'],
    )
    expect(update(null)).toBe('Change the configuration')
  })

  it('stays readable for an action that the console does not know', () => {
    expect(changeTitle(change({ action: 'Teleport', commit: null }))).toBe('Change the service')
  })
})

describe('the steps of a change', () => {
  it('follow a build until its release', () => {
    const running = { release: null }
    expect(
      words(change({ ...running, build: build({ progress: 'Queued', startedAtUtc: null }) })),
    ).toEqual(['running: waiting to start', 'none: waiting', 'none: waiting'])
    expect(
      words(change({ ...running, build: build({ progress: 'Running', phase: 'Building' }) })),
    ).toEqual(['running: building the image', 'none: waiting', 'none: waiting'])
    expect(words(change(running))).toEqual([
      'done: 1 min 12 s',
      'running: starting',
      'none: waiting',
    ])
  })

  it('stop at the step that failed and claim nothing after it', () => {
    expect(
      words(change({ stoppedAt: 'Build', release: null, build: build({ progress: 'Failed' }) })),
    ).toEqual(['failed: failed', 'none: not reached', 'none: not reached'])
    expect(words(change({ stoppedAt: 'Release', release: null }))).toEqual([
      'done: 1 min 12 s',
      'failed: not made',
      'none: not reached',
    ])
    expect(
      words(change({ stoppedAt: 'Rollout', release: release({ outcome: 'Failed' }) })).at(2),
    ).toBe('failed: failed')
  })

  it('tell a hidden build from no build', () => {
    const edited = change({ action: 'Update', build: null, commit: null })
    expect(words(edited, unknown, false).at(0)).toBe('none: not needed')
    const built = change({ action: 'SourceBuild', build: null, commit: null })
    expect(words(built, unknown, false).at(0)).toBe('unknown: not shown to you')
    expect(words(change({ build: null })).at(0)).toBe('none: built outside vPole')
  })

  it('count instances only for the current release', () => {
    const now = {
      revision: 14,
      placement: placement(),
      observed: observed([pod(), pod()], { ready: true }),
    }
    expect(words(change(), now).at(2)).toBe('done: applied')
    expect(words(change({ release: release({ isCurrent: true }) }), now).at(2)).toBe(
      'done: 2 of 2 instances ready',
    )
    expect(words(change({ release: release({ outcome: 'Superseded' }) }), now).at(2)).toBe(
      'none: replaced by a newer release',
    )
  })

  it('end as replaced when a newer build took over a deployment that kept failing', () => {
    // The server closes the build with its image, and the release as superseded.
    const replaced = change({ release: release({ outcome: 'Superseded' }) })
    const retrying = placement({ status: 'Pending', failedAttempts: 3 })
    expect(words(replaced, { revision: 14, placement: retrying, observed: null })).toEqual([
      'done: 1 min 12 s',
      'done: image 4f1c9ab',
      'none: replaced by a newer release',
    ])
  })

  it('do not count the instances of an earlier release for the current one', () => {
    const current = change({ release: release({ isCurrent: true }) })
    const earlier = pod({ currentGeneration: false, releaseId: 'release-12' })
    const starting = pod({ ready: false, reasons: ['ContainerCreating'] })
    expect(
      words(current, {
        revision: 14,
        placement: placement(),
        observed: observed([earlier, starting]),
      }).at(2),
    ).toBe('running: 0 of 2 instances ready')
    const broken = pod({ ready: false, reasons: ['ImageRunsAsRoot'] })
    expect(
      words(current, {
        revision: 14,
        placement: placement(),
        observed: observed([earlier, broken]),
      }).at(2),
    ).toBe('failed: 0 of 2 instances ready')
  })

  it('do not guess what the current release does without an observation', () => {
    const current = change({ release: release({ isCurrent: true }) })
    expect(words(current).at(2)).toBe('unknown: applied, instances not known')
    expect(
      words(current, {
        revision: 14,
        placement: placement({ status: 'Failed', failedAttempts: 2, retryable: true }),
        observed: null,
      }).at(2),
    ).toBe('running: trying again')
  })

  it('do not take the instances of one release for those of another', () => {
    const newer = change({
      release: release({ id: 'release-15', revision: 15, isCurrent: true }),
    })
    const now = {
      revision: 14,
      placement: placement({ status: 'Failed', failedAttempts: 2, retryable: true }),
      observed: observed([pod(), pod()], { ready: true }),
    }
    expect(words(newer, now).at(2)).toBe('unknown: applied, instances not known')
    expect(isLive(newer, now)).toBe(false)
  })
})

describe('the releases that still run', () => {
  it('are those of ready instances of an earlier generation', () => {
    const earlier = pod({ currentGeneration: false, releaseId: 'release-12' })
    expect(earlierReleases(observed([earlier, earlier, pod()]))).toEqual({
      ids: ['release-12'],
      unknown: false,
    })
    expect(earlierReleases(observed([pod({ ...earlier, ready: false })]))).toEqual({
      ids: [],
      unknown: false,
    })
  })

  it('are none while pods of the current generation still carry the earlier release', () => {
    expect(earlierReleases(observed([pod({ releaseId: 'release-13' })]))).toEqual({
      ids: [],
      unknown: false,
    })
  })

  it('are not known when an instance does not name its release', () => {
    expect(earlierReleases(observed([pod({ currentGeneration: false, releaseId: null })]))).toEqual(
      { ids: [], unknown: true },
    )
    expect(earlierReleases(null)).toEqual({ ids: [], unknown: false })
  })
})

it('marks as live only the releases of ready instances', () => {
  const current = change({
    release: release({ id: 'release-15', revision: 15, isCurrent: true }),
  })
  const before = change()
  const old = pod({ currentGeneration: false })
  const starting = pod({ ready: false, releaseId: 'release-15' })
  const live = (pods: ObservedWorkloadPod[]) =>
    [current, before].map((item) =>
      isLive(item, { revision: 15, placement: null, observed: observed(pods) }),
    )
  expect(live([old, starting])).toEqual([false, true])
  expect(live([old, pod({ releaseId: 'release-15' })])).toEqual([true, true])
  // The pods were kept by the apply and carry the earlier ID for a moment.
  expect(live([pod()])).toEqual([true, false])
  expect(live([starting])).toEqual([false, false])
  expect(isLive(current, { revision: 15, placement: null, observed: null })).toBe(false)
})

it.each([
  [['Error'], 'The container stopped with an error. Its logs may say why.'],
  [['CrashLoopBackOff'], 'The container stops soon after each start. Its logs may say why.'],
  // Two instances of a release that ends at its start, seen at different moments.
  [
    ['Error', 'CrashLoopBackOff'],
    'The container stops soon after each start. Its logs may say why.',
  ],
  [
    ['ErrImagePull', 'ImagePullBackOff'],
    'The image could not be pulled from the registry. The cluster keeps trying.',
  ],
])('explains %s once and without its code', (codes, text) => {
  const pods = codes.map((code) => pod({ ready: false, reasons: [code] }))
  expect(instanceProblems(observed(pods))).toEqual([text])
})

it('names a problem of the current instances once', () => {
  const broken = pod({ ready: false, reasons: ['ImageRunsAsRoot'] })
  const earlier = pod({ ready: false, currentGeneration: false, reasons: ['CrashLoopBackOff'] })
  expect(instanceProblems(observed([broken, broken, earlier]))).toEqual([
    expect.stringMatching(/^The image runs as root.* Set a User ID above 0/),
  ])
})

it.each([
  ['2026-12-26T10:00:45Z', '45 s'],
  ['2026-12-26T10:02:00Z', '2 min'],
  ['2026-12-26T11:05:00Z', '1 h 5 min'],
  ['2026-12-26T12:00:00Z', '2 h'],
  ['2026-12-26T09:59:00Z', null],
  [null, null],
])('measures the time until %s as %s', (end, expected) => {
  expect(duration('2026-12-26T10:00:00Z', end)).toBe(expected)
})

it('links only web pages of a CI system', () => {
  expect(webAddress('https://ci.example.com/runs/1')).toBe('https://ci.example.com/runs/1')
  expect(webAddress('javascript:alert(1)')).toBeNull()
  expect(webAddress('runs/1')).toBeNull()
  expect(webAddress(null)).toBeNull()
})
