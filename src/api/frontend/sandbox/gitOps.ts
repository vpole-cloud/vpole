// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { locationIdentity } from '../src/modules/gitops/lifecycleModel'
import { gitOpsRunFixture, gitOpsSourceFixture } from '../src/modules/gitops/testFixtures'
import type {
  Diagnostic,
  GitOpsOperation,
  GitOpsPreview,
  GitOpsRun,
  GitOpsSource,
  PreviewAction,
  ResourceIdentity,
  RunStatus,
  SourceResource,
} from '../src/modules/gitops/types'
import { gitConnection } from '../ui-tests/support/sourceBuilds'

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
/** A full commit ID that starts with `short`. */
const commit = (short: string) => short.padEnd(40, '3f9a1c7e')

const resourceTypes: Record<string, string> = {
  WebService: 'pole/web-service',
  FunctionApp: 'pole/function-app',
  PostgresCluster: 'pole/postgresql',
  RedisService: 'pole/redis',
  Secret: 'pole/secret',
  BackupDestination: 'pole/backup-destination',
}
const identity = (kind: string, name: string, resourceId = `git-${name}`): ResourceIdentity => ({
  kind,
  name,
  resourceId,
})
const managed = (
  item: ResourceIdentity,
  lastRunId: string,
  changes: Partial<SourceResource> = {},
): SourceResource => ({
  ...item,
  resourceTypeId: resourceTypes[item.kind] ?? null,
  materialization: 'Created',
  pendingRemoval: false,
  blocker: null,
  lastRunId,
  ...changes,
})

interface Example {
  source: GitOpsSource
  runs: GitOpsRun[]
  resources: SourceResource[]
  operations: Record<string, GitOpsOperation[]>
  plans: GitOpsPreview[]
}

const run = (
  sourceId: string,
  id: string,
  status: RunStatus,
  short: string | null,
  minutes: number,
  changes: Partial<GitOpsRun> = {},
): GitOpsRun => ({
  ...gitOpsRunFixture,
  id,
  sourceId,
  status,
  commit: short && commit(short),
  createdAtUtc: minutesAgo(minutes),
  trigger: 'Poll',
  requestedByUserId: null,
  configurationRevision: 3,
  generation: 40,
  ...changes,
})
const counts = (changes: Partial<NonNullable<GitOpsRun['operations']>> = {}) => ({
  create: 0,
  update: 0,
  noOp: 0,
  blocked: 0,
  pending: 0,
  lifecycle: null,
  ...changes,
})
const diagnostic = (code: string, changes: Partial<Diagnostic> = {}): Diagnostic => ({
  code,
  file: null,
  document: null,
  field: null,
  resource: null,
  missingReference: null,
  blockers: [],
  omittedBlockerCount: 0,
  hiddenBlockerCount: 0,
  ...changes,
})
const operation = (
  item: ResourceIdentity,
  action: NonNullable<GitOpsOperation['plan']>['action'],
  changedFields: string[] = [],
  changes: Partial<GitOpsOperation> = {},
): GitOpsOperation => ({
  ...item,
  phase: 'Configure',
  status: 'Succeeded',
  blocker: null,
  changed: action !== 'NoOp',
  plan: { action, revision: 3, evaluatedAtUtc: minutesAgo(5), changedFields },
  lifecycle: null,
  ...changes,
})

const source = (
  id: string,
  repository: string,
  changes: Omit<Partial<GitOpsSource>, 'repository' | 'synchronization'> & {
    directory?: string
    /** The commits seen on the branch, accepted by a run and fully applied. */
    commits: [string | null, string | null, string | null]
    current?: boolean
  },
): GitOpsSource => {
  const { directory = '', commits, current = false, ...rest } = changes
  const [observed, attempted, applied] = commits.map((short) => short && commit(short))
  return {
    ...gitOpsSourceFixture,
    id,
    revision: 3,
    repository: {
      ...gitOpsSourceFixture.repository,
      connectionId: gitConnection.id,
      externalRepositoryId: '9001',
      manifestDirectory: directory,
      displayUrl: `https://github.com/example-organisation/${repository}`,
    },
    synchronization: {
      requestedGeneration: 40,
      completedGeneration: current ? 39 : 40,
      observedCommit: observed,
      attemptedCommit: attempted,
      fullyAppliedCommit: applied,
      currentRunId: (current && rest.latestRun?.id) || null,
      latestRunId: rest.latestRun?.id ?? null,
    },
    status: rest.latestRun?.status ?? 'Queued',
    ...rest,
  }
}

const removalWarnings = ['DataMayBeLost', 'NoAutomaticDataMigration', 'ProtectedData']
const action = (
  item: ResourceIdentity,
  kind: PreviewAction['action'],
  changes: Partial<PreviewAction> = {},
): PreviewAction => ({
  id: `${item.kind}/${item.resourceId}`,
  resource: item,
  action: kind,
  replacement: null,
  dependencies: [],
  changedFields: [],
  warnings: [],
  erasure: null,
  ...changes,
})
const plan = (
  { revision, inventory, repository }: GitOpsSource,
  id: string,
  intent: string,
  actions: PreviewAction[],
  changes: Partial<GitOpsPreview> = {},
): GitOpsPreview => {
  const count = (kind: PreviewAction['action']) =>
    actions.filter((item) => item.action === kind).length
  return {
    id,
    revision: 1,
    sourceRevision: revision,
    inventoryRevision: inventory.revision,
    intent,
    state: 'AwaitingConfirmation',
    commit: intent === 'Detach' ? null : commit('5e0b7d2'),
    createdAtUtc: minutesAgo(2),
    runId: null,
    input:
      intent === 'Detach'
        ? { kind: 'Inventory' }
        : {
            kind: 'Repository',
            repository: locationIdentity(repository),
            desiredHash: 'b1946ac92492d2347c6235b4d2',
          },
    summary: {
      apply: count('Apply'),
      adopt: count('Adopt'),
      remove: count('Remove'),
      replace: count('Replace'),
      retain: count('Retain'),
      detach: count('Detach'),
      total: actions.length,
      warnings: [...new Set(actions.flatMap((item) => item.warnings))].sort(),
    },
    actions: {
      items: actions,
      page: 1,
      pageSize: 100,
      hasMore: false,
      total: actions.length,
    },
    ...changes,
  }
}

/** The branch and vPole have the same commit. Other examples of the sandbox link to this source. */
const synced = (): Example => {
  const id = 'source-platform'
  const payments = identity('WebService', 'payments-gateway', 'svc-payments')
  const mail = identity('FunctionApp', 'invoice-mail', 'fn-invoice-mail')
  const secret = identity('Secret', 'stripe-keys', 'secret-stripe')
  const storage = identity('BackupDestination', 'archive-eu', 'dest-git')
  const connection = identity('ResourceConnection', 'payments-orders')
  const latest = run(id, 'run-7', 'ConfigurationApplied', 'c0ffee1', 18, {
    trigger: 'Webhook',
    operations: counts({ create: 1, update: 1, noOp: 2 }),
  })
  return {
    source: source(id, 'platform', {
      directory: 'clusters/production',
      commits: ['c0ffee1', 'c0ffee1', 'c0ffee1'],
      inventory: { owned: 5, pendingRemoval: 0, revision: 4 },
      latestRun: latest,
    }),
    runs: [
      latest,
      run(id, 'run-6', 'AlreadyCurrent', '91bd4e0', 190, {
        trigger: 'Manual',
        requestedByUserId: 'user-ada',
        operations: counts({ noOp: 3 }),
      }),
      run(id, 'run-5', 'ConfigurationApplied', '91bd4e0', 1500, {
        trigger: 'Webhook',
        operations: counts({ update: 2, noOp: 1 }),
      }),
      run(id, 'run-4', 'Superseded', '3aa7c55', 1512, { trigger: 'Webhook' }),
      run(id, 'run-3', 'ConfigurationApplied', '27f0a9b', 4300, {
        trigger: 'Manual',
        requestedByUserId: 'user-ada',
        operations: counts({ create: 3 }),
      }),
    ],
    resources: [storage, connection, mail, secret, payments].map((item) => managed(item, 'run-7')),
    operations: {
      'run-7': [
        operation(connection, 'Create'),
        operation(payments, 'Update', ['spec.image.tag', 'spec.instances']),
        operation(secret, 'NoOp'),
        operation(storage, 'NoOp'),
      ],
    },
    plans: [],
  }
}

/** Applied, but two resources are no longer in Git. Every task has an example plan here. */
const tasks = (): Example => {
  const id = 'source-shop'
  const storefront = identity('WebService', 'storefront', 'svc-storefront')
  const sessions = identity('RedisService', 'sessions-cache', 'rd-sessions')
  const keys = identity('Secret', 'shop-keys')
  const worker = identity('WebService', 'worker')
  const importer = identity('WebService', 'old-importer')
  const cache = identity('RedisService', 'cache')
  const latest = run(id, 'run-shop-9', 'ConfigurationApplied', '5e0b7d2', 6, {
    operations: counts({ update: 1, noOp: 3 }),
  })
  const shop = source(id, 'shop', {
    directory: 'deploy',
    commits: ['5e0b7d2', '5e0b7d2', '5e0b7d2'],
    inventory: { owned: 6, pendingRemoval: 2, revision: 11 },
    latestRun: latest,
  })
  const removed = [importer, cache]
  const all = [cache, sessions, keys, importer, storefront, worker]
  return {
    source: shop,
    runs: [
      latest,
      run(id, 'run-shop-8', 'LifecycleCompleted', 'e81d3b4', 2900, {
        trigger: 'Manual',
        requestedByUserId: 'user-ada',
        operations: counts({
          lifecycle: {
            adopt: 1,
            remove: 0,
            replace: 0,
            retain: 0,
            detach: 0,
            pendingCleanup: 0,
            awaitingConfirmation: 0,
          },
        }),
        lifecycle: { previewId: 'plan-adopted', authorization: 'UserConfirmed' },
      }),
    ],
    resources: all.map((item) =>
      managed(item, 'run-shop-9', { pendingRemoval: removed.includes(item) }),
    ),
    operations: {
      'run-shop-9': [
        operation(storefront, 'Update', ['spec.environment.LOG_LEVEL']),
        operation(sessions, 'NoOp'),
        operation(keys, 'NoOp'),
        operation(worker, 'NoOp'),
      ],
      'run-shop-8': [
        operation(sessions, 'Adopt', [], {
          phase: null,
          plan: null,
          lifecycle: {
            actionId: 'adopt-sessions',
            action: 'Adopt',
            lastCompletedStep: 'Adopted',
            replacementResourceId: null,
            replacementName: null,
            changedFields: ['spec.memory'],
          },
        }),
      ],
    },
    plans: [
      plan(shop, 'plan-changes', 'ResourceChanges', [
        action(storefront, 'Apply', { changedFields: ['spec.image.tag'] }),
        action(importer, 'Retain'),
        action(cache, 'Retain'),
      ]),
      plan(shop, 'plan-adopt', 'Adoption', [
        action(identity('WebService', 'checkout', 'svc-checkout'), 'Adopt', {
          changedFields: ['spec.instances', 'spec.environment.CURRENCY'],
        }),
        action(identity('PostgresCluster', 'orders-primary', 'pg-orders'), 'Adopt'),
      ]),
      plan(shop, 'plan-remove', 'Removal', [action(importer, 'Remove')]),
      plan(shop, 'plan-replace', 'Replacement', [
        action(worker, 'Replace', {
          replacement: identity('WebService', 'order-worker'),
          warnings: ['Downtime', 'IdentityWillChange', 'NoAutomaticDataMigration'],
        }),
      ]),
      plan(shop, 'plan-wait', 'ResourceChanges', [
        action(storefront, 'Apply', { changedFields: ['spec.image.tag'] }),
        action(sessions, 'Replace', {
          replacement: identity('RedisService', 'sessions-cache', 'rd-sessions-new'),
          warnings: [
            ...removalWarnings,
            'Downtime',
            'IdentityWillChange',
            'PlanWaitsForErasure',
            'RedisDataRetainedUntilDeletionDeadline',
            'ReplacementWaitsForErasure',
          ].sort(),
          erasure: { afterSeconds: 604_800, atUtc: null },
        }),
      ]),
      plan(
        shop,
        'plan-move',
        'Relocation',
        [
          action(storefront, 'Apply', { changedFields: ['spec.image.tag'] }),
          action(importer, 'Retain'),
          action(cache, 'Retain'),
        ],
        {
          input: {
            kind: 'Repository',
            repository: {
              provider: 'GitHub',
              connectionId: gitConnection.id,
              externalRepositoryId: '9001',
              branch: 'main',
              manifestDirectory: 'vpole',
            },
            desiredHash: 'b1946ac92492d2347c6235b4d2',
          },
          commit: commit('77ac01e'),
        },
      ),
      plan(
        shop,
        'plan-detach',
        'Detach',
        all.map((item) => action(item, 'Detach')),
      ),
      plan(
        shop,
        'plan-old',
        'Removal',
        [action(importer, 'Remove'), action(cache, 'Remove', { warnings: removalWarnings })],
        { inventoryRevision: 9, createdAtUtc: minutesAgo(3100), commit: commit('e81d3b4') },
      ),
      plan(
        shop,
        'plan-adopted',
        'Adoption',
        [action(sessions, 'Adopt', { changedFields: ['spec.memory'] })],
        {
          state: 'Confirmed',
          revision: 2,
          inventoryRevision: 9,
          createdAtUtc: minutesAgo(2905),
          commit: commit('e81d3b4'),
          runId: 'run-shop-8',
        },
      ),
    ],
  }
}

/** A run is applying a newer commit. */
const syncing = (): Example => {
  const id = 'source-search'
  const latest = run(id, 'run-search-3', 'Applying', 'a47e9d0', 1, {
    trigger: 'Webhook',
    operations: counts({ noOp: 1, pending: 2 }),
  })
  const items = [
    identity('ResourceGroup', 'search'),
    identity('WebService', 'search-api'),
    identity('WebService', 'indexer'),
  ]
  const latestApplied = run(id, 'run-search-2', 'ConfigurationApplied', '60c2f18', 1440, {
    operations: counts({ noOp: 3 }),
  })
  return {
    source: source(id, 'search', {
      commits: ['a47e9d0', 'a47e9d0', '60c2f18'],
      current: true,
      inventory: { owned: 3, pendingRemoval: 0, revision: 6 },
      latestRun: latest,
    }),
    runs: [latest, latestApplied],
    resources: items.map((item) => managed(item, latestApplied.id)),
    operations: {
      [latest.id]: [
        operation(items[0], 'NoOp'),
        operation(items[1], 'Update', ['spec.image.tag'], { status: 'Pending', changed: false }),
        operation(identity('Secret', 'search-token'), 'Create', [], {
          status: 'Pending',
          changed: false,
        }),
      ],
    },
    plans: [],
  }
}

/** Git could not be read five times. */
const failed = (): Example => {
  const id = 'source-billing'
  const latest = run(id, 'run-billing-12', 'Failed', 'd90b6f3', 34, {
    trigger: 'Webhook',
    diagnostics: [diagnostic('RepositoryTemporarilyUnavailable')],
  })
  const items = [identity('WebService', 'billing-api'), identity('PostgresCluster', 'billing')]
  return {
    source: source(id, 'billing', {
      commits: ['d90b6f3', 'd90b6f3', '18e4c70'],
      inventory: { owned: 2, pendingRemoval: 0, revision: 5 },
      latestRun: latest,
    }),
    runs: [
      latest,
      run(id, 'run-billing-11', 'ConfigurationApplied', '18e4c70', 2900, {
        operations: counts({ noOp: 2 }),
      }),
    ],
    resources: items.map((item) => managed(item, 'run-billing-11')),
    operations: {},
    plans: [],
  }
}

/** A mistake in a manifest. */
const blocked = (): Example => {
  const id = 'source-reports'
  const latest = run(id, 'run-reports-5', 'Blocked', 'f2b8e61', 52, {
    trigger: 'Webhook',
    diagnostics: [
      diagnostic('UnknownField', {
        file: 'services/reports.yaml',
        document: 1,
        field: 'spec.instancez',
      }),
    ],
  })
  const reports = identity('WebService', 'reports')
  return {
    source: source(id, 'reports', {
      commits: ['f2b8e61', 'f2b8e61', '0d6a3c9'],
      inventory: { owned: 1, pendingRemoval: 0, revision: 2 },
      latestRun: latest,
    }),
    runs: [latest],
    resources: [managed(reports, 'run-reports-4')],
    operations: {},
    plans: [],
  }
}

/** The branch no longer has a database, and the prune policy may not delete its data alone. */
const approval = (): Example => {
  const id = 'source-customers'
  const database = identity('PostgresCluster', 'customers-archive')
  const sync = identity('WebService', 'customers-sync')
  const api = identity('WebService', 'customers-api')
  const latest = run(id, 'run-customers-8', 'AwaitingConfirmation', 'bb41c7a', 25, {
    trigger: 'Webhook',
    diagnostics: [diagnostic('AwaitingConfirmation')],
    operations: counts({
      pending: 3,
      lifecycle: {
        adopt: 0,
        remove: 2,
        replace: 0,
        retain: 0,
        detach: 0,
        pendingCleanup: 0,
        awaitingConfirmation: 2,
      },
    }),
    lifecycle: { previewId: 'plan-customers', authorization: 'AwaitingConfirmation' },
  })
  const customers = source(id, 'customers', {
    prune: 'Prune',
    commits: ['bb41c7a', 'bb41c7a', '4c9e2d8'],
    inventory: { owned: 3, pendingRemoval: 2, revision: 8 },
    latestRun: latest,
  })
  return {
    source: customers,
    runs: [latest],
    resources: [database, api, sync].map((item) =>
      managed(item, latest.id, { pendingRemoval: item !== api }),
    ),
    operations: {},
    plans: [
      plan(
        customers,
        'plan-customers',
        'ResourceChanges',
        [
          action(api, 'Apply', { changedFields: ['spec.environment.ARCHIVE_URL'] }),
          action(sync, 'Remove'),
          action(database, 'Remove', {
            warnings: removalWarnings,
            dependencies: [`${sync.kind}/${sync.resourceId}`],
          }),
        ],
        { commit: commit('bb41c7a'), createdAtUtc: minutesAgo(25) },
      ),
    ],
  }
}

/** Paused after a run that another resource blocked. */
const paused = (serviceId: string): Example => {
  const id = 'source-previews'
  const cache = identity('RedisService', 'cache', 'redis-cache')
  const latest = run(id, 'run-blocked', 'Blocked', '7be5a02', 700, {
    diagnostics: [blockedBy(cache, serviceId)],
  })
  return {
    source: source(id, 'previews', {
      activity: 'Paused',
      commits: ['7be5a02', '7be5a02', '55d0e9c'],
      inventory: { owned: 1, pendingRemoval: 1, revision: 3 },
      latestRun: latest,
    }),
    runs: [latest],
    resources: [managed(cache, latest.id, { pendingRemoval: true })],
    operations: {},
    plans: [],
  }
}

const detached = (): Example => {
  const id = 'source-legacy'
  const latest = run(id, 'run-legacy-2', 'LifecycleCompleted', null, 20000, {
    trigger: 'Manual',
    requestedByUserId: 'user-ada',
    lifecycle: { previewId: 'plan-legacy', authorization: 'UserConfirmed' },
  })
  const legacy = source(id, 'legacy-site', {
    activity: 'Detached',
    commits: ['19fa7e6', '19fa7e6', '19fa7e6'],
    inventory: { owned: 0, pendingRemoval: 0, revision: 9 },
    latestRun: latest,
  })
  return {
    source: legacy,
    runs: [latest],
    resources: [],
    operations: {},
    plans: [
      plan(
        legacy,
        'plan-legacy',
        'Detach',
        [action(identity('WebService', 'legacy-site'), 'Detach')],
        {
          state: 'Confirmed',
          revision: 2,
          inventoryRevision: 8,
          createdAtUtc: minutesAgo(20010),
          runId: latest.id,
        },
      ),
    ],
  }
}

/** The reason of a refused plan: a connection that somebody made by hand still uses `cache`. */
export const blockedBy = (cache: ResourceIdentity, serviceId: string): Diagnostic =>
  diagnostic('GitLifecycleDependencyRetained', {
    resource: cache,
    blockers: [
      {
        resource: { kind: 'ResourceConnection', name: 'api-cache', resourceId: 'connection' },
        required: cache,
        managedBy: 'Manual',
        sourceId: null,
        presence: 'Active',
        page: { resourceTypeId: 'pole/web-service', resourceId: serviceId },
      },
    ],
  })

/** Git sources in every state. `service` is the web service whose connection blocks a plan. */
export const gitOpsExamples = (service: { id: string }): Example[] => [
  synced(),
  tasks(),
  syncing(),
  failed(),
  blocked(),
  approval(),
  paused(service.id),
  detached(),
]
