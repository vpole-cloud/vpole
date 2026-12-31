// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import type { PostgresCluster } from '../postgres/types'
import {
  databasesIn,
  protectedDatabases,
  protectionWords,
  type ProtectionFacts,
} from './protection'
import type { BackupArchive, BackupOperation, BackupPolicy } from './types'

const now = Date.parse('2026-11-12T12:00:00Z')
const cluster = { id: 'db', name: 'orders', resourceGroupId: 'group' } as PostgresCluster
const archive = {
  id: 'archive',
  resourceId: 'db',
  resourceName: 'orders',
  resourceGroupId: 'group',
  resourceType: 'pole/postgresql',
  destinationId: 'storage',
  active: true,
} as BackupArchive
const policy: BackupPolicy = {
  id: 'policy',
  name: 'orders-backups',
  resourceId: 'db',
  resourceType: 'pole/postgresql',
  resourceGroupId: 'group',
  archiveId: 'archive',
  destinationId: 'storage',
  schedule: '0 3 * * *',
  suspended: false,
  retentionDays: 14,
  revision: 1,
  appliedRevision: 1,
  deleting: false,
  lastSuccessfulBackupAt: '2026-11-12T03:10:00Z',
  walArchivingStatus: 'Healthy',
}
const operation = (changes: Partial<BackupOperation> = {}): BackupOperation => ({
  id: 'operation',
  resourceGroupId: 'group',
  policyId: 'policy',
  archiveId: 'archive',
  kind: 'ScheduledBackup',
  state: 'Succeeded',
  createdAt: '2026-11-12T03:00:00Z',
  updatedAt: '2026-11-12T03:10:00Z',
  ...changes,
})
const only = (changes: Partial<ProtectionFacts> = {}) =>
  protectedDatabases({
    policies: [policy],
    archives: [archive],
    clusters: [cluster],
    operations: [operation()],
    seesDatabases: () => true,
    seesBackups: () => true,
    now,
    ...changes,
  })[0]
const word = (changes?: Partial<ProtectionFacts>) => protectionWords[only(changes).state].label
const withPolicy = (changes: Partial<BackupPolicy>, operations: BackupOperation[] | null = []) =>
  word({ policies: [{ ...policy, ...changes }], operations })

const failed = operation({ state: 'Failed', createdAt: '2026-11-12T11:00:00Z' })
const running = operation({ state: 'Running', createdAt: '2026-11-12T11:00:00Z' })

it('has one word for every state, in the order of the checks', () => {
  expect(word()).toBe('Protected')
  expect(withPolicy({ deleting: true, failureCode: 'x' }, [failed])).toBe('Stopping')
  expect(withPolicy({ failureCode: 'x' }, [failed])).toBe('Backups not working')
  expect(withPolicy({ walArchivingStatus: 'Failing' }, [failed])).toBe('Last copy failed')
  expect(withPolicy({ lastSuccessfulBackupAt: null }, [failed])).toBe('Last copy failed')
  expect(withPolicy({ lastSuccessfulBackupAt: null }, [running])).toBe('First copy running')
  expect(withPolicy({ lastSuccessfulBackupAt: null })).toBe('No copy yet')
  expect(withPolicy({ walArchivingStatus: 'Failing', suspended: true })).toBe(
    'Recent changes not saved',
  )
  expect(withPolicy({ suspended: true, lastSuccessfulBackupAt: '2026-11-01T03:10:00Z' })).toBe(
    'Paused',
  )
  expect(word({ policies: [] })).toBe('Stopped')
  expect(word({ policies: [], archives: [] })).toBe('Not protected')
})

it('forgets a failure after a later good copy, and counts an interrupted copy as failed', () => {
  expect(withPolicy({}, [operation({ state: 'Failed', createdAt: '2026-11-12T03:00:00Z' })])).toBe(
    'Protected',
  )
  expect(withPolicy({}, [{ ...failed, state: 'Interrupted' }])).toBe('Last copy failed')
  expect(withPolicy({}, [{ ...failed, kind: 'Restore' }])).toBe('Protected')
})

it('never calls a database protected when its failed copy is no longer among the newest operations', () => {
  const others = Array.from({ length: 50 }, (_, index) =>
    operation({ id: `other-${index}`, archiveId: 'archive-of-another-database' }),
  )
  const old = { ...policy, lastSuccessfulBackupAt: '2026-11-11T03:10:00Z' }
  expect(word({ policies: [old], operations: others })).toBe('No recent copy')
})

/** The word at a time for a schedule and the last good copy. November 1, 8 and 15, 2026 are Sundays. */
const scheduled = (schedule: string, lastSuccessfulBackupAt: string, time: string) =>
  word({
    policies: [{ ...policy, schedule, lastSuccessfulBackupAt }],
    operations: [],
    now: Date.parse(time),
  })

it.each([
  ['daily', '0 3 * * *', '2026-11-11T03:10:00Z', '2026-11-12T03:59:00Z', '2026-11-12T04:00:00Z'],
  ['weekly', '0 3 * * 0', '2026-11-01T03:10:00Z', '2026-11-08T03:59:00Z', '2026-11-08T04:00:00Z'],
])('finds a missed %s copy an hour after its time', (_, schedule, last, before, after) => {
  expect(scheduled(schedule, last, before)).toBe('Protected')
  expect(scheduled(schedule, last, after)).toBe('No recent copy')
})

it.each([
  // Weekly on Sunday, moved to Monday on Tuesday the 3rd: the next copy is on Monday the 9th.
  [
    '0 3 * * 1',
    '2026-11-01T03:10:00Z',
    ['2026-11-03T12:00:00Z', '2026-11-08T12:00:00Z', '2026-11-09T03:59:00Z'],
    '2026-11-09T04:00:00Z',
  ],
  // Daily at 14:00, moved to 10:00 of the same day at 15:00: the next copy is at 10:00 tomorrow.
  [
    '0 10 * * *',
    '2026-11-11T14:10:00Z',
    ['2026-11-11T15:00:00Z', '2026-11-12T09:00:00Z'],
    '2026-11-13T11:00:00Z',
  ],
  // Daily at 03:00, moved to 10:00 at noon: 31 hours pass until the next copy, and none is missed.
  [
    '0 10 * * *',
    '2026-11-11T03:10:00Z',
    ['2026-11-11T12:00:00Z', '2026-11-12T08:00:00Z', '2026-11-12T10:59:00Z'],
    '2026-11-12T11:00:00Z',
  ],
])(
  'does not miss a copy that a changed schedule never planned: %s',
  (schedule, last, times, missed) => {
    for (const time of times) expect(scheduled(schedule, last, time), time).toBe('Protected')
    expect(scheduled(schedule, last, missed)).toBe('No recent copy')
  },
)

it('waits for the second planned time after a copy made by hand', () => {
  const last = '2026-11-11T20:00:00Z'
  expect(scheduled('0 3 * * *', last, '2026-11-12T12:00:00Z')).toBe('Protected')
  expect(scheduled('0 3 * * *', last, '2026-11-13T04:00:00Z')).toBe('No recent copy')
})

it('gives a planned copy an hour and does not count a running one as missed', () => {
  const old = { lastSuccessfulBackupAt: '2026-11-11T03:10:00Z' }
  const at = (time: string, operations: BackupOperation[] = []) =>
    word({ policies: [{ ...policy, ...old }], operations, now: Date.parse(time) })
  expect(at('2026-11-12T03:59:00Z')).toBe('Protected')
  expect(at('2026-11-12T04:00:00Z')).toBe('No recent copy')
  expect(at('2026-11-12T06:00:00Z', [running])).toBe('Protected')
})

it('says that the state is not known without the operations, but keeps what the policy shows', () => {
  expect(word({ operations: null })).toBe('State not known')
  expect(withPolicy({ failureCode: 'x' }, null)).toBe('Backups not working')
  expect(withPolicy({ lastSuccessfulBackupAt: null }, null)).toBe('No copy yet')
  expect(withPolicy({ lastSuccessfulBackupAt: '2026-11-10T03:10:00Z' }, null)).toBe(
    'No recent copy',
  )
  expect(withPolicy({ suspended: true }, null)).toBe('Paused')
})

it('calls a database deleted only when the databases are known and visible', () => {
  expect(only({ clusters: [] }).cluster).toBeNull()
  expect(only({ clusters: null }).cluster).toBeUndefined()
  expect(only({ clusters: [], seesDatabases: () => false }).cluster).toBeUndefined()
  // The status of its backups does not depend on the databases.
  expect(word({ clusters: null })).toBe('Protected')
  expect(only({ clusters: null }).name).toBe('orders')
})

it('does not call a database unprotected when the reader cannot see its backups', () => {
  const hidden = { policies: [], archives: [], seesBackups: () => false }
  expect(word(hidden)).toBe('State not known')
  expect(only(hidden).cluster).toBe(cluster)
})

it.each(['Deleting', 'Purging'] as const)(
  'raises no alarm for a database that is deleted: %s',
  (lifecycle) => {
    const clusters = [{ ...cluster, lifecycle }]
    const missed = { ...policy, lastSuccessfulBackupAt: '2026-11-01T03:10:00Z' }
    expect(word({ policies: [missed] })).toBe('No recent copy')
    expect(word({ policies: [missed], clusters })).toBe('Database deleted')
    expect(word({ policies: [], archives: [], clusters })).toBe('Database deleted')
    // What a user asked for goes on.
    expect(word({ policies: [{ ...policy, deleting: true }], clusters })).toBe('Stopping')
    expect(word({ policies: [], clusters })).toBe('Stopped')
  },
)

it('puts what needs attention first', () => {
  const databases = protectedDatabases({
    policies: [policy, { ...policy, id: 'b', resourceId: 'broken', failureCode: 'x' }],
    archives: [archive],
    clusters: [cluster, { ...cluster, id: 'broken', name: 'broken' }, { ...cluster, id: 'new' }],
    operations: [],
    seesDatabases: () => true,
    seesBackups: () => true,
    now,
  })
  expect(databases.map((item) => item.id)).toEqual(['broken', 'new', 'db'])
})

it('finds the databases of a storage also by the copies that stay there', () => {
  const old = { ...archive, id: 'old', active: false, destinationId: 'earlier' }
  const databases = [only({ archives: [archive, old] })]
  expect(databasesIn(databases, 'earlier')).toHaveLength(1)
  expect(databasesIn(databases, 'storage')).toHaveLength(1)
  expect(databasesIn(databases, 'another')).toHaveLength(0)
})
