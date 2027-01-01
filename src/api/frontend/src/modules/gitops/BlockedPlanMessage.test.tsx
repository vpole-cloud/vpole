// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { responseError } from '../../api/transport'
import { AppContext } from '../../shell/AppContext'
import { createTestApp } from '../../test/TestApp'
import { safeGitOpsError } from './api'
import {
  BlockedPlanError,
  blockedPlanNextStep,
  blockedPlanSentence,
  manifestSentence,
  type BlockedPlanContext,
} from './blockedPlan'
import { BlockedPlanMessage } from './BlockedPlanMessage'
import { RunDiagnostics } from './RunDiagnostics'
import { canAdoptManual, declarableKinds, kindLabel } from './resourceKinds'
import { gitOpsRunFixture } from './testFixtures'
import { gitOpsTestServices } from './testServices'
import type { BlockedPlanReason, GitOpsRun, PlanBlocker } from './types'

const cache = { kind: 'RedisService', name: 'cache', resourceId: 'redis' }
const blocker = (changes: Partial<PlanBlocker> = {}): PlanBlocker => ({
  resource: { kind: 'ResourceConnection', name: 'api-cache', resourceId: 'connection' },
  required: cache,
  managedBy: 'Manual',
  sourceId: null,
  presence: 'Active',
  page: { resourceTypeId: 'pole/web-service', resourceId: 'api' },
  ...changes,
})
const reason = (changes: Partial<BlockedPlanReason> = {}): BlockedPlanReason => ({
  code: 'GitLifecycleDependencyRetained',
  resource: cache,
  missingReference: null,
  blockers: [],
  omittedBlockerCount: 0,
  hiddenBlockerCount: 0,
  ...changes,
})
const resourceTypes = [
  { id: 'pole/redis', label: 'Redis', viewId: 'redis' },
  { id: 'pole/web-service', label: 'Web service', viewId: 'web-services' },
  { id: 'pole/gitops-source', label: 'GitOps source', viewId: 'gitops' },
]

let app: ReturnType<typeof createTestApp>
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  app = createTestApp()
})
afterEach(async () => {
  await act(async () => app.root.unmount())
  app.container.remove()
})
async function render(content: React.ReactNode, types = resourceTypes) {
  const services = gitOpsTestServices({ resourceTypes: types })
  services.navigation.resourceHref = (item) => `/${item.resourceTypeId}/${item.resourceId}`
  await act(async () =>
    app.root.render(<AppContext.Provider value={services}>{content}</AppContext.Provider>),
  )
  return app.container
}
const show = (value: BlockedPlanReason, context: BlockedPlanContext = 'preview') =>
  render(<BlockedPlanMessage reason={value} context={context} />)
const items = () => [...app.container.querySelectorAll('li')].map((item) => item.textContent)

describe('the blockers', () => {
  it('names a connection made by hand and links to the page that manages it', async () => {
    const view = await show(reason({ blockers: [blocker()] }))

    expect(view.textContent).toContain(
      'Redis cache cannot be removed or replaced, because other resources still use it. GitLifecycleDependencyRetained',
    )
    expect(items()).toEqual([
      'Connection api-cache, not managed by Git. Delete it first. Or adopt it into this source, so that one plan can include both.',
    ])
    expect(view.querySelector('a')?.getAttribute('href')).toBe('/pole/web-service/api')
    expect(view.textContent).toContain('Then choose “Show plan” again.')
    expect(view.querySelector('[role="alert"]')).not.toBeNull()
  })

  it('gives each manager its own next step and links to another source', async () => {
    await show(
      reason({
        blockers: [
          blocker({ managedBy: 'AnotherSource', sourceId: 'other' }),
          blocker({ resource: { ...cache, resourceId: '2' }, managedBy: 'ThisSourceDeclared' }),
          blocker({ resource: { ...cache, resourceId: '3' }, managedBy: 'ThisSourceRemoved' }),
          blocker({ resource: { ...cache, resourceId: '4' }, presence: 'Deleting' }),
          blocker({ presence: 'Suspended' }),
        ],
      }),
    )

    expect(items()).toEqual([
      'Connection api-cache, managed by another source. Remove it in that source first. Open that source',
      'Redis cache, still declared in this source. Remove its declaration from this source too.',
      'Redis cache, no longer declared in this source. Remove it first, in a plan of its own.',
      'Redis cache, already being deleted. Wait until the deletion ends.',
      'Connection api-cache, suspended until a deleted resource is restored. Delete it first. Then this plan can go on.',
    ])
    expect(app.container.querySelector('a[href="/pole/gitops-source/other"]')).not.toBeNull()
  })

  it('says which plan helps when the plan itself keeps the blocker', async () => {
    const kept = reason({ blockers: [blocker({ managedBy: 'ThisSourceKept' })] })
    const view = await show(kept)

    expect(items()).toEqual([
      'Connection api-cache, no longer declared in this source, and the plan keeps it. Make a plan with the task “Apply the branch” and choose “Remove them”. It removes every resource of this source whose manifest is gone.',
    ])
    expect(view.textContent).toContain('Then choose “Show plan” again.')
    // A synchronization would keep it again.
    for (const context of ['run', 'paused-run'] as const)
      expect(blockedPlanNextStep(kept.code, context, kept.blockers)).toBe(
        'This was the state when the run ended.',
      )
  })

  it('does not offer Git for a kind that Git cannot manage', async () => {
    const archive = { kind: 'BackupArchive', name: 'old', resourceId: 'archive' }
    await show(reason({ blockers: [blocker({ resource: archive, page: null })] }))

    expect(items()).toEqual(['Backup history old, not managed by Git. Delete it first.'])
    expect(app.container.querySelector('a')).toBeNull()
  })

  it('shows plain text when the console has no page for the type', async () => {
    const view = await render(
      <BlockedPlanMessage
        reason={reason({
          blockers: [blocker({ managedBy: 'AnotherSource', sourceId: 'other' })],
        })}
        context="preview"
      />,
      [],
    )

    expect(view.textContent).toContain('api-cache')
    expect(view.querySelector('a')).toBeNull()
  })

  it('says what each blocker uses when they use different resources', async () => {
    const view = await show(reason({ resource: null, blockers: [blocker()] }))

    expect(view.textContent).toContain(
      'The plan is blocked, because other resources still use what it removes or replaces.',
    )
    expect(items()[0]).toContain('not managed by Git. It uses Redis cache. Delete it first.')
  })

  it('counts the blockers that it does not list', async () => {
    await show(reason({ blockers: [blocker()], omittedBlockerCount: 5, hiddenBlockerCount: 2 }))

    expect(items().slice(1)).toEqual(['and 5 more', 'and 2 more that you cannot see'])
  })

  it.each([
    [1, '1 resource that you cannot see still uses a resource of this plan.'],
    [2, '2 resources that you cannot see still use a resource of this plan.'],
  ])('gives only the number of %i hidden blockers', async (hiddenBlockerCount, text) => {
    const view = await show(reason({ resource: null, hiddenBlockerCount }))

    expect(view.textContent).toContain(text)
    expect(view.querySelector('li')).toBeNull()
    expect(view.querySelector('strong')).toBeNull()
  })
})

describe('the reason', () => {
  it('does not claim a removal when nothing is known about the blockers', async () => {
    expect((await show(reason())).textContent).toContain('Redis cache is still in use.')
  })

  it('names the reference that is missing', async () => {
    const view = await show(
      reason({
        code: 'DeclarationReferenceUnavailable',
        missingReference: { kind: 'ResourceGroup', name: 'absent' },
      }),
    )
    expect(view.textContent).toContain(
      'Redis cache uses Resource group absent, which is unavailable.',
    )
  })

  it('uses neutral words for names that the caller may not see', async () => {
    const view = await show(reason({ code: 'DeclarationReferenceUnavailable', resource: null }))
    expect(view.textContent).toContain(
      'A resource of this source uses another resource, which is unavailable.',
    )
  })

  it.each([
    ['ResourceDeleting', 'is being deleted'],
    ['destination-name-exists', 'already has the name or address'],
    ['BindingNameExists', 'already has the name or address'],
    ['ImmutablePlacementChange', 'cannot be changed after it was created'],
    ['destination-identity-immutable', 'cannot be changed after it was created'],
    ['destination-in-another-scope', 'same resource group and isolation scope as the database'],
    ['destination-not-created', 'cannot be adopted in the same plan'],
    ['SecretKeysInUse', 'is still in use'],
    ['QuotaUnavailable', 'quota'],
    ['KeptConnectionConflict', 'write connectionEnvironment: {}'],
    ['ConnectedPortRemoved', 'remove the connection first'],
    ['SecretUnavailable', 'cannot use its secret'],
    ['credential-grant-denied', 'cannot use its secret'],
    ['WebServiceLifecycleBuildInProgress', 'still running'],
    ['revision-conflict', 'changed while the plan was built'],
    ['DeploymentTargetUnavailable', 'missing or unavailable'],
    ['SomethingNew', 'The change of {resource} was refused.'],
    ['constructor', 'The change of {resource} was refused.'],
  ])('explains the code %s of a kind', (code, text) => {
    expect(blockedPlanSentence(reason({ code }))).toContain(text)
  })

  it.each([
    ['GitLifecycleUnsupported', 'GitOps cannot remove or adopt a resource of this source.'],
    ['OwnershipConflict', 'Another source declares a resource of this source.'],
    [
      'LifecycleDependencyBlocked',
      'An earlier step that a resource of this source depends on is blocked.',
    ],
    ['ResourceDeleting', 'A resource of this source is being deleted.'],
  ])('writes the sentence of %s correctly without a name', async (code, text) => {
    expect((await show(reason({ code, resource: null }))).textContent).toContain(text)
  })

  // The codes that a run stores without a file and without a resource.
  it.each([
    'AwaitingConfirmation',
    'ExecutionInfrastructureFailure',
    'GitLifecycleApprovalStale',
    'InvalidCommit',
    'InvalidManifestEncoding',
    'InvalidPath',
    'LifecycleDependencyBlocked',
    'QuotaUnavailable',
    'RepositoryAccessDenied',
    'RepositoryAccessUnavailable',
    'RepositoryCommitMismatch',
    'RepositoryDirectoryNotFound',
    'RepositoryNotFound',
    'RepositoryProviderUnavailable',
    'RepositoryRefNotFound',
    'RepositoryTemporarilyUnavailable',
    'SizeLimit',
    'StoredSnapshotInvalid',
    'UnsafeArchive',
  ])('has words for the run code %s', (code) => {
    expect(blockedPlanSentence(reason({ code, resource: null }))).not.toContain('no description')
  })

  it('offers adoption only for kinds that the adoption form has', () => {
    expect(declarableKinds).toEqual(
      expect.arrayContaining(['BackupPolicy', 'SeaweedFSService', 'TelemetryDestination']),
    )
    expect(declarableKinds.filter((kind) => !canAdoptManual(kind))).toEqual(['TelemetryBinding'])
    expect(canAdoptManual('TelemetryGroupDefault')).toBe(false)
  })

  it('has words for an unknown code without a resource', () => {
    expect(blockedPlanSentence(reason({ code: 'LifecyclePreviewBlocked', resource: null }))).toBe(
      'vPole has no description for this reason.',
    )
  })

  it('asks for two commits instead of another plan when an adopted policy gets a new destination', () => {
    for (const context of ['preview', 'run'] as const)
      expect(blockedPlanNextStep('destination-not-created', context)).toBe(
        'First commit only the destination and apply it. Then adopt the policy with a second commit.',
      )
    expect(blockedPlanNextStep('destination-not-created', 'closed-run')).not.toContain('commit')
  })

  it('asks to adopt a resource where it is before it moves', () => {
    const code = 'GitLifecycleAdoptionPlacementNotCreated'
    expect(blockedPlanSentence(reason({ code }))).toContain('cannot be adopted in the same plan')
    expect(blockedPlanNextStep(code, 'preview')).toContain('First adopt it where it is')
    expect(blockedPlanNextStep(code, 'closed-run')).not.toContain('First')
  })

  it('asks to adopt an existing resource in the same plan as the others', () => {
    const code = 'DeclarationAdoptionRequired'
    const sentence = blockedPlanSentence(reason({ code }))
    expect(sentence).toContain('has to be adopted')
    expect(sentence).toContain('If it is deleted, restore or erase it first.')
    for (const context of ['preview', 'run', 'confirmed-run', 'paused-run'] as const) {
      const step = blockedPlanNextStep(code, context)
      expect(step).toContain('“Apply the branch”')
      expect(step).toContain('with every resource that the plan names')
      expect(step).toContain('write its current value first')
    }
    expect(blockedPlanNextStep(code, 'closed-run')).not.toContain('Apply the branch')
    expect(blockedPlanNextStep(code, 'unfinished-run')).toContain('vPole tries again')
  })

  it('names the resource that has the new name and the way to swap two names', () => {
    const code = 'GitLifecycleReplacementNameInUse'
    expect(blockedPlanSentence(reason({ code }))).toContain('The new name belongs to {resource}')
    expect(blockedPlanNextStep(code, 'preview')).toContain('Choose a free name')
    expect(blockedPlanNextStep(code, 'preview')).toContain('use a free name in between')
  })

  it('has no next step when there is nothing to solve', () => {
    expect(blockedPlanNextStep('GitLifecycleNoChanges', 'preview')).toBeNull()
  })

  it('asks for a new commit when the stored manifests cannot be read', () => {
    for (const context of ['run', 'paused-run', 'confirmed-run'] as const)
      expect(blockedPlanNextStep('StoredSnapshotInvalid', context)).toContain(
        'Push a new commit to the branch.',
      )
    expect(manifestSentence('FieldRemoved')).toContain('Remove it from the manifest.')
  })

  it('takes the label of a registered type', () => {
    expect(
      kindLabel('PostgresCluster', [{ id: 'pole/postgresql', label: 'PG', viewId: 'p' }]),
    ).toBe('PG')
    expect(kindLabel('IsolationScope', [])).toBe('Isolation scope')
    expect(kindLabel('Unknown', [])).toBe('Unknown')
  })
})

describe('a stored run', () => {
  const run = (changes: Partial<GitOpsRun> = {}): GitOpsRun => ({
    ...gitOpsRunFixture,
    diagnostics: [
      { ...reason({ blockers: [blocker()] }), file: null, document: null, field: null },
    ],
    ...changes,
  })
  const confirmed = { previewId: 'preview', authorization: 'UserConfirmed' as const }

  it.each([
    [run(), 'Active', 'ended. Choose “Sync now” to make a new plan.'],
    [run(), 'Paused', 'ended. Choose “Resume syncing” to make a new plan.'],
    [run(), 'Detached', 'This was the state when the run ended.'],
    [run({ lifecycle: confirmed }), 'Paused', 'To try again, make a new plan.'],
    [run({ status: 'WaitingRetry' }), 'Active', 'The run has not ended. vPole tries again.'],
  ] as const)('says what happens next', async (value, activity, text) => {
    const view = await render(<RunDiagnostics run={value} activity={activity} />)

    expect(view.textContent).toContain(text)
    expect(view.textContent).toContain('Connection api-cache')
    expect(view.querySelector('[role]')).toBeNull()
  })

  it('keeps the place in a manifest', async () => {
    const view = await render(
      <RunDiagnostics
        activity="Active"
        run={run({
          diagnostics: [
            {
              ...reason({ code: 'InvalidDeclaration', resource: null }),
              file: 'app.yaml',
              document: 2,
              field: 'spec',
            },
          ],
        })}
      />,
    )
    expect(view.textContent).toBe('InvalidDeclaration · app.yaml · document 2 · spec')
  })

  it.each([20, 30])('states the limit of %i characters for a name', async (limit) => {
    const view = await render(
      <RunDiagnostics
        activity="Active"
        run={run({
          diagnostics: [
            {
              ...reason({ code: `NameLongerThan${limit}`, resource: null }),
              file: 'app.yaml',
              document: 2,
              field: 'metadata.name',
            },
          ],
        })}
      />,
    )
    expect(view.textContent).toBe(
      `This name is longer than ${limit} characters. · app.yaml · document 2 · metadata.name`,
    )
  })

  it('explains an apiVersion that vPole does not know', async () => {
    const view = await render(
      <RunDiagnostics
        activity="Active"
        run={run({
          diagnostics: [
            {
              ...reason({ code: 'UnsupportedApiVersion', resource: null }),
              file: 'app.yaml',
              document: 1,
              field: 'apiVersion',
            },
          ],
        })}
      />,
    )
    expect(view.textContent).toBe(
      'This manifest uses an apiVersion that vPole does not support. Use gitops.vpole.cloud/v1alpha1. · app.yaml · document 1 · apiVersion',
    )
  })
})

describe('the problem of the API', () => {
  const problem = (body: object) =>
    responseError(new Response(JSON.stringify(body), { status: 409 }))

  it('keeps its reason and hides its free text', async () => {
    const error = safeGitOpsError(
      await problem({
        code: 'gitops.preview-blocked',
        detail: 'private detail',
        reason: 'GitLifecycleDependencyRetained',
        resource: cache,
        blockers: [blocker()],
        omittedBlockerCount: 0,
        hiddenBlockerCount: 0,
      }),
    )
    expect(error).toBeInstanceOf(BlockedPlanError)
    expect((error as BlockedPlanError).reason).toEqual(reason({ blockers: [blocker()] }))
    expect(error.message).not.toContain('private')
    expect(safeGitOpsError(error)).toBe(error)
  })

  it('stays an ordinary error without a reason or with another code', async () => {
    for (const body of [
      { code: 'gitops.preview-blocked' },
      { code: 'gitops.preview-stale', reason: 'GitLifecycleNoChanges' },
    ])
      expect(safeGitOpsError(await problem(body))).not.toBeInstanceOf(BlockedPlanError)
  })
})
