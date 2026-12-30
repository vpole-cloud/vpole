// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Example plans for the mockup of issue #494. Nothing here comes from an API: the contract is a draft.
import type {
  DeletionPlan,
  DeletionStep,
  PlannedDeletion,
  PlannedDisconnection,
  PlannedResource,
} from '../src/data/deletionPlan'

export const mockupViewId = 'deletion-mockup'
export const mockupSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'configuration', label: 'Configuration' },
  { id: 'activity', label: 'Activity' },
]

const day = 86_400_000
const at = (days: number) => new Date(Date.now() + days * day).toISOString()

const applications = 'Applications'
const data = 'Customer data'
const resource = (
  resourceType: string,
  resourceId: string,
  name: string,
  group: string | null = applications,
): PlannedResource => ({ resourceType, resourceId, name, group })

const checkout = resource('pole/web-service', 'svc-checkout', 'checkout')
const payments = resource('pole/web-service', 'svc-payments', 'payments-gateway')
const storefront = resource('pole/web-service', 'svc-storefront', 'storefront')
const shopJobs = resource('pole/function-app', 'fn-shop-jobs', 'shop-jobs')
const checkoutDatabase = resource('pole/postgresql', 'pg-checkout', 'checkout-db')
const orders = resource('pole/postgresql', 'pg-orders', 'orders-primary', data)
const staging = resource('pole/postgresql', 'pg-staging', 'staging', data)
const documents = resource('pole/seaweedfs', 'sw-documents', 'documents', data)
const secret = resource('pole/secret', 'secret-db', 'payments-database')
const telemetry = resource('pole/telemetry-destination', 'otlp-main', 'main-otlp')

const deletion = (
  item: PlannedResource,
  changes: Partial<PlannedDeletion> = {},
): PlannedDeletion => ({
  resource: item,
  needs: null,
  parts: [],
  data: 'None',
  lastBackup: null,
  ...changes,
})
const backup = {
  completedAtUtc: at(-0.4),
  storage: { resourceId: 'dest-s3', name: 'offsite-s3' },
}
const uses = (
  item: PlannedResource,
  loses: PlannedResource,
  variables: string[] = [],
  use: PlannedDisconnection['use'] = 'Network',
): PlannedDisconnection => ({ resource: item, loses, use, variables })

const plan = (changes: Partial<DeletionPlan> & Pick<DeletionPlan, 'deletions'>): DeletionPlan => ({
  confirmation: changes.blockers?.length ? null : 'draft',
  resource: changes.deletions[0].resource,
  disconnections: { visible: [], hiddenCount: 0 },
  keptForDays: 7,
  alreadyDeleted: [],
  blockers: [],
  nameRequired: false,
  ...changes,
})

const usedDatabase = plan({
  deletions: [
    deletion(checkoutDatabase, {
      parts: [
        { kind: 'Connection', count: 5 },
        { kind: 'BackupSchedule', count: 1 },
      ],
      data: 'Kept',
      lastBackup: backup,
    }),
  ],
  disconnections: {
    visible: [
      uses(checkout, checkoutDatabase, ['ORDERS_HOST', 'ORDERS_PORT']),
      uses(payments, checkoutDatabase, ['DATABASE_HOST']),
      uses(shopJobs, checkoutDatabase),
    ],
    hiddenCount: 2,
  },
})

const loyalty = 'Loyalty programme'
const member = (type: string, name: string) => resource(type, `mockup-${name}`, name, loyalty)
const members: PlannedDeletion[] = [
  ...['points', 'rewards', 'partner-portal', 'mailer'].map((name) =>
    deletion(member('pole/web-service', name), { parts: [{ kind: 'Address', count: 1 }] }),
  ),
  ...['import-members', 'expire-points'].map((name) => deletion(member('pole/function-app', name))),
  deletion(member('pole/postgresql', 'loyalty-db'), {
    parts: [{ kind: 'BackupSchedule', count: 1 }],
    data: 'Kept',
    lastBackup: backup,
  }),
  deletion(member('pole/postgresql', 'loyalty-reports'), { data: 'Kept', lastBackup: 'None' }),
  deletion(member('pole/redis', 'loyalty-cache'), { data: 'Kept' }),
  deletion(member('pole/seaweedfs', 'receipts'), {
    parts: [{ kind: 'Bucket', count: 2 }],
    data: 'Kept',
  }),
  ...['partner-token', 'mail-password'].map((name) =>
    deletion(member('pole/secret', name), { data: 'Erased' }),
  ),
]

export interface DeletionExample {
  id: string
  title: string
  /** The resource in a sentence. */
  kind: string
  resource: PlannedResource
  start: 'question' | 'progress' | 'kept'
  plan: DeletionPlan
  /** What the server answers instead of accepting the first confirmation. */
  changed?: DeletionPlan
  read?: 'loading' | 'failed'
  steps?: DeletionStep[]
  stillRunning?: string
  comesBack?: string
  /** The state of the mockup with the resource to restore first, or with what is erased too. */
  restoreFirst?: { name: string; example: string }
  erasedToo?: { name: string; example: string }[]
}

const databaseReturns = 'the same data, passwords, address and connections'

export const deletionExamples: DeletionExample[] = [
  {
    id: 'service',
    title: 'Web service without data',
    kind: 'web service',
    resource: storefront,
    start: 'question',
    plan: plan({
      deletions: [
        deletion(storefront, {
          parts: [
            { kind: 'Address', count: 1 },
            { kind: 'Connection', count: 2 },
          ],
        }),
      ],
    }),
  },
  {
    id: 'database-used',
    title: 'PostgreSQL that services use, also in hidden groups, with a backup',
    kind: 'database',
    resource: checkoutDatabase,
    start: 'question',
    plan: usedDatabase,
  },
  {
    id: 'database-no-backup',
    title: 'PostgreSQL without any backup',
    kind: 'database',
    resource: staging,
    start: 'question',
    plan: plan({ deletions: [deletion(staging, { data: 'Kept', lastBackup: 'None' })] }),
  },
  {
    id: 'database-and-seaweedfs',
    title: 'PostgreSQL that holds the metadata of a SeaweedFS',
    kind: 'database',
    resource: orders,
    start: 'question',
    plan: plan({
      deletions: [
        deletion(orders, {
          parts: [{ kind: 'Connection', count: 1 }],
          data: 'Kept',
          lastBackup: backup,
        }),
        deletion(documents, {
          needs: orders,
          parts: [
            { kind: 'Bucket', count: 1 },
            { kind: 'Connection', count: 1 },
          ],
          data: 'Kept',
        }),
      ],
      disconnections: {
        visible: [uses(checkout, orders, ['ORDERS_HOST']), uses(storefront, documents)],
        hiddenCount: 0,
      },
    }),
  },
  {
    id: 'database-after-seaweedfs',
    title: 'The same, but the SeaweedFS was deleted three days ago',
    kind: 'database',
    resource: orders,
    start: 'question',
    plan: plan({
      deletions: [deletion(orders, { data: 'Kept', lastBackup: backup })],
      alreadyDeleted: [{ resource: documents, needs: orders, keptUntilUtc: at(4) }],
      disconnections: { visible: [uses(checkout, orders, ['ORDERS_HOST'])], hiddenCount: 0 },
    }),
  },
  {
    id: 'secret-used',
    title: 'Secret in use',
    kind: 'secret',
    resource: secret,
    start: 'question',
    plan: plan({
      deletions: [deletion(secret, { data: 'Erased' })],
      disconnections: {
        visible: [
          uses(checkout, secret, ['ORDERS_PASSWORD'], 'SecretValues'),
          uses(shopJobs, secret, ['DATABASE_PASSWORD'], 'SecretValues'),
          uses(telemetry, secret, [], 'TelemetryExport'),
        ],
        hiddenCount: 0,
      },
    }),
  },
  {
    id: 'blocked-build',
    title: 'Blocked: a build is running',
    kind: 'web service',
    resource: checkout,
    start: 'question',
    plan: plan({
      deletions: [
        deletion(checkout, {
          parts: [
            { kind: 'Address', count: 2 },
            { kind: 'Connection', count: 4 },
            { kind: 'DeploymentToken', count: 1 },
          ],
        }),
      ],
      disconnections: { visible: [uses(storefront, checkout)], hiddenCount: 0 },
      blockers: [
        {
          code: 'BuildRunning',
          resource: checkout,
          at: { ...checkout, section: 'deployments' },
        },
      ],
    }),
  },
  {
    id: 'blocked-git',
    title: 'Blocked: managed by Git',
    kind: 'web service',
    resource: payments,
    start: 'question',
    plan: plan({
      deletions: [deletion(payments, { parts: [{ kind: 'Connection', count: 1 }] })],
      blockers: [
        {
          code: 'ManagedByGit',
          resource: payments,
          at: {
            resourceType: 'pole/gitops-source',
            resourceId: 'source-platform',
            name: 'the Git source',
          },
        },
      ],
    }),
  },
  {
    id: 'blocked-hidden',
    title: 'Blocked: a SeaweedFS in a hidden group has its metadata here',
    kind: 'database',
    resource: orders,
    start: 'question',
    plan: plan({
      deletions: [deletion(orders, { data: 'Kept', lastBackup: backup })],
      blockers: [{ code: 'HiddenDependent', resource: orders, at: null }],
    }),
  },
  {
    id: 'changed',
    title: 'The plan became out of date (delete it once to see it)',
    kind: 'database',
    resource: checkoutDatabase,
    start: 'question',
    plan: usedDatabase,
    changed: {
      ...usedDatabase,
      confirmation: 'draft-2',
      disconnections: {
        ...usedDatabase.disconnections,
        visible: [
          ...usedDatabase.disconnections.visible,
          uses(storefront, checkoutDatabase, ['REPORTS_HOST']),
        ],
      },
    },
  },
  {
    id: 'plan-failed',
    title: 'The plan could not be loaded',
    kind: 'database',
    resource: checkoutDatabase,
    start: 'question',
    plan: usedDatabase,
    read: 'failed',
  },
  {
    id: 'progress-failed',
    title: 'Progress with a failed step',
    kind: 'database',
    resource: orders,
    start: 'progress',
    plan: usedDatabase,
    comesBack: databaseReturns,
    steps: [
      { id: 'access', label: 'Close access for checkout and storefront', state: 'Done' },
      {
        id: 'documents',
        label: 'Stop documents, keep its data',
        state: 'Failed',
        failure: 'The cluster did not answer. vPole tries again by itself in 4 minutes.',
      },
      { id: 'orders', label: 'Stop orders-primary, keep its data', state: 'Waiting' },
    ],
  },
  {
    id: 'kept',
    title: 'Deleted database whose data is kept',
    kind: 'database',
    resource: checkoutDatabase,
    start: 'kept',
    plan: usedDatabase,
    comesBack: `${databaseReturns}, and its backups run again`,
  },
  {
    id: 'kept-running',
    title: 'Deleted database that could not stop yet',
    kind: 'database',
    resource: staging,
    start: 'kept',
    plan: plan({ deletions: [deletion(staging, { data: 'Kept', lastBackup: 'None' })] }),
    comesBack: databaseReturns,
    stillRunning:
      'Its instances still run, because the database was not healthy when it was deleted. vPole stops them when it recovers and does not force it, to protect the data.',
  },
  {
    id: 'kept-both',
    title: 'Deleted database with its SeaweedFS (open "Erase now")',
    kind: 'database',
    resource: orders,
    start: 'kept',
    plan: plan({ deletions: [deletion(orders, { data: 'Kept', lastBackup: backup })] }),
    comesBack: `${databaseReturns}, and its backups run again`,
    erasedToo: [{ name: documents.name, example: 'kept-seaweedfs' }],
  },
  {
    id: 'kept-seaweedfs',
    title: 'Deleted SeaweedFS whose database is deleted too',
    kind: 'SeaweedFS',
    resource: documents,
    start: 'kept',
    plan: plan({ deletions: [deletion(documents, { data: 'Kept' })] }),
    comesBack: 'the same files, buckets, keys, address and connections',
    restoreFirst: { name: orders.name, example: 'kept-both' },
  },
  {
    id: 'group',
    title: 'Preview for #495: a group with many resources',
    kind: 'group',
    resource: resource('pole/resource-group', 'group-loyalty', loyalty, null),
    start: 'question',
    plan: plan({
      resource: resource('pole/resource-group', 'group-loyalty', loyalty, null),
      deletions: members,
      disconnections: {
        visible: [uses(checkout, member('pole/web-service', 'points'), ['LOYALTY_HOST'])],
        hiddenCount: 1,
      },
      nameRequired: true,
    }),
  },
]

/** The steps of a deletion that was just confirmed. */
export const stepsOf = ({ deletions, disconnections }: DeletionPlan): DeletionStep[] => [
  ...(disconnections.visible.length + disconnections.hiddenCount
    ? [{ id: 'access', label: 'Close the access of what uses it', state: 'Running' as const }]
    : []),
  ...[...deletions].reverse().map(({ resource: item, data: kept }) => ({
    id: item.resourceId,
    label: kept === 'Kept' ? `Stop ${item.name}, keep its data` : `Delete ${item.name}`,
    state: 'Waiting' as const,
  })),
]

export const keptDates = () => ({ deletedAtUtc: at(-0.05), keptUntilUtc: at(6.95) })
