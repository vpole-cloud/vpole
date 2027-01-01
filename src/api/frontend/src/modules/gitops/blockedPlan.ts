// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { runExecuting } from './model'
import { canAdoptManual } from './resourceKinds'
import type { BlockedPlanReason, GitOpsRun, PlanBlocker, SourceActivity } from './types'

/** A preview that vPole refused, with what the server says about the reason. */
export class BlockedPlanError extends ApiError {
  readonly reason: BlockedPlanReason
  constructor(message: string, source: ApiError, reason: BlockedPlanReason) {
    super(message, source.status, {}, source.code)
    this.reason = reason
  }
}

export function blockedPlanReason(error: ApiError): BlockedPlanReason | null {
  const problem = error.problem as (Partial<BlockedPlanReason> & { reason?: unknown }) | undefined
  if (error.code !== 'gitops.preview-blocked' || typeof problem?.reason !== 'string') return null
  return {
    code: problem.reason,
    resource: problem.resource ?? null,
    missingReference: problem.missingReference ?? null,
    blockers: problem.blockers ?? [],
    omittedBlockerCount: problem.omittedBlockerCount ?? 0,
    hiddenBlockerCount: problem.hiddenBlockerCount ?? 0,
  }
}

/** Where the message is shown. It decides what the person can do next. */
export type BlockedPlanContext =
  'preview' | 'run' | 'confirmed-run' | 'paused-run' | 'unfinished-run' | 'closed-run'

export function runContext(run: GitOpsRun, activity: SourceActivity): BlockedPlanContext {
  if (runExecuting(run)) return 'unfinished-run'
  if (activity === 'Detached' || activity === 'Deleted') return 'closed-run'
  // Sync does not repeat a plan that a person confirmed, and a source that is detaching has no Sync.
  if (run.lifecycle?.authorization === 'UserConfirmed' || activity === 'Detaching')
    return 'confirmed-run'
  return activity === 'Paused' ? 'paused-run' : 'run'
}

// `{resource}` and `{missing}` stand for the names, which the message shows apart from the text.
const retained = 'GitLifecycleDependencyRetained'
const unreadableSnapshot = 'StoredSnapshotInvalid'
const adoptionPlacement = 'GitLifecycleAdoptionPlacementNotCreated'
const adoptionRequired = 'DeclarationAdoptionRequired'
const newNameInUse = 'GitLifecycleReplacementNameInUse'
const nothingToSolve = new Set(['GitLifecycleNoChanges', 'AwaitingConfirmation'])
const changedMeanwhile = 'Something changed while the plan was built.'
const repositoryUnreadable = 'The repository cannot be read. Check the connection.'
const earlierStep = 'An earlier step that {resource} depends on is blocked.'

const sentences: Record<string, string> = {
  GitLifecycleOperationInProgress:
    'A build or a deployment of {resource} is running. Wait until it ends.',
  GitLifecycleRetainPolicyRequired: 'Change the prune policy of the source to Retain first.',
  GitLifecycleNoChanges: 'There is nothing to change.',
  GitLifecycleUnsupported: 'GitOps cannot remove or adopt {resource}.',
  GitLifecycleResourceProtected: '{resource} is protected and cannot be removed this way.',
  GitLifecycleDependencyCycle:
    'The changes depend on each other in a circle. Split them into two commits.',
  GitLifecycleApprovalStale: 'The approved plan is out of date.',
  [adoptionPlacement]:
    '{resource} cannot be adopted in the same plan that creates its resource group or isolation scope.',
  [newNameInUse]: 'The new name belongs to {resource}, which this source manages too.',
  DeclarationIdentityChanged:
    '{resource} does not fit this plan. Check its name and whether its manifest is in the branch.',
  DeclarationManagedResourceMissing:
    '{resource} no longer exists, although this source manages it.',
  [adoptionRequired]:
    '{resource} already exists outside this source and has to be adopted. If it is deleted, restore or erase it first.',
  DeclarationReplacementRequired:
    'This change needs a replacement of {resource}. Use the task “Rename or replace a resource”.',
  DeclarationPreconditionsChanged: changedMeanwhile,
  StaleExecution: changedMeanwhile,
  DeclarationReferenceUnavailable: '{resource} uses {missing}, which is unavailable.',
  DeclarationDependencyBlocked: earlierStep,
  LifecycleDependencyBlocked: earlierStep,
  DeclarationPostconditionFailed: '{resource} did not reach the declared state.',
  DeclarationPlanningUnsupported: 'GitOps cannot plan this change of {resource}.',
  OwnershipConflict: 'Another source declares {resource}.',
  AwaitingConfirmation: 'When the run ended, its plan waited for approval.',
  RepositoryProviderUnavailable: repositoryUnreadable,
  RepositoryAccessUnavailable: repositoryUnreadable,
  RepositoryTemporarilyUnavailable: repositoryUnreadable,
  RepositoryAccessDenied: 'vPole has no access to the repository. Check the connection.',
  RepositoryNotFound: 'The repository does not exist, or the connection cannot see it.',
  RepositoryRefNotFound: 'The branch does not exist in the repository.',
  RepositoryDirectoryNotFound: 'The manifest directory does not exist in the branch.',
  RepositoryCommitMismatch: 'The repository returned another commit than vPole asked for.',
  InvalidCommit: 'The repository returned a commit that vPole cannot read.',
  InvalidPath: 'The manifest directory is not a valid path.',
  InvalidManifestEncoding: 'A manifest is not valid UTF-8 text.',
  SizeLimit: 'The repository has more files or larger files than vPole accepts.',
  UnsafeArchive:
    'The repository has content that vPole does not accept, such as a link or an unsafe path.',
  [unreadableSnapshot]:
    'vPole stored these manifests in an earlier version and can no longer read them.',
  ExecutionInfrastructureFailure: 'An attempt failed because of an internal error of vPole.',
}

/** Codes of the manifest reader. The others are shown as they are, with their file and field. */
const manifestSentences: Record<string, string> = {
  UnsupportedApiVersion:
    'This manifest uses an apiVersion that vPole does not support. Use gitops.vpole.cloud/v1alpha1.',
  FieldRemoved: 'vPole no longer has this field. Remove it from the manifest.',
}
export const manifestSentence = (code: string) => {
  // The kinds have different limits, so the code has the number.
  const limit = /^NameLongerThan(\d+)$/.exec(code)?.[1]
  if (limit) return `This name is longer than ${limit} characters.`
  return Object.hasOwn(manifestSentences, code) ? manifestSentences[code] : undefined
}

/** Codes of the resource kinds. The first match counts, so the narrow patterns come first. */
const kindSentences: readonly [RegExp, string][] = [
  [
    /^(ResourceDeleting|policy-stopping|destination-cleanup-pending)$/,
    '{resource} is being deleted. Wait until that ends.',
  ],
  [
    /^ExplicitAdoptionRequired$|NameExists$|-name-exists$|AlreadyReserved$|LocationConflict$|^(source-policy|telemetry-binding)-exists$/,
    'Another resource already has the name or address of {resource}.',
  ],
  [
    /^Immutable|-immutable$|^PlacementChanged$|^StorageShrinkUnsupported$/,
    'A changed field of {resource} cannot be changed after it was created.',
  ],
  [
    /^(SecretKeysInUse|destination-in-use|telemetry-destination-in-use|ManagedDatabaseDependency)$/,
    '{resource} is still in use.',
  ],
  [
    /^destination-in-another-scope$/,
    'The destination of {resource} must be in the same resource group and isolation scope as the database.',
  ],
  [
    /^destination-not-created$/,
    '{resource} cannot be adopted in the same plan that creates its destination.',
  ],
  [/^QuotaUnavailable$/, 'The quota does not allow this change of {resource}.'],
  [
    /^KeptConnectionConflict$/,
    '{resource} keeps its connections, and they do not fit its declared variables and secrets. Give the variable another name, or write connectionEnvironment: {} to stop using the connections.',
  ],
  [
    /^ConnectedPortRemoved$/,
    'Another resource is connected to a port that this change removes or renames in {resource}. Keep the port, or remove the connection first.',
  ],
  [
    /^(Secret|Consumer|Bootstrap|Binding|Credential)|credential|^telemetry-secret-/,
    '{resource} cannot use its secret. Check the secret, its keys and its binding.',
  ],
  [
    /^(WebServiceLifecycleBuildInProgress|PendingRevision)$/,
    'An earlier change of {resource} is still running. Wait until it ends.',
  ],
  [
    /^(ExpectedRevisionConflict|revision-conflict|source-revision-changed)$/,
    '{resource} changed while the plan was built.',
  ],
  [
    /Unavailable$|-unavailable$|Missing$|Ambiguous$|^not-found$/,
    'Something that {resource} needs is missing or unavailable.',
  ],
]

const count = (number: number, one: string, many: string) =>
  `${number} ${number === 1 ? one : many}`

/** What is wrong, without the next step. */
export function blockedPlanSentence(reason: BlockedPlanReason): string {
  if (reason.code === retained) {
    if (reason.blockers.length > 0)
      return reason.resource
        ? '{resource} cannot be removed or replaced, because other resources still use it.'
        : 'The plan is blocked, because other resources still use what it removes or replaces.'
    // A refusal without blockers can be about a resource that stays, so it does not mention a removal.
    return reason.hiddenBlockerCount > 0
      ? `${count(reason.hiddenBlockerCount, 'resource that you cannot see still uses', 'resources that you cannot see still use')} a resource of this plan.`
      : '{resource} is still in use.'
  }
  const known = Object.hasOwn(sentences, reason.code) ? sentences[reason.code] : undefined
  return (
    known ??
    kindSentences.find(([code]) => code.test(reason.code))?.[1] ??
    (reason.resource
      ? 'The change of {resource} was refused.'
      : 'vPole has no description for this reason.')
  )
}

/** What to do after the cause is gone, with the labels of the buttons. */
export function blockedPlanNextStep(
  code: string,
  context: BlockedPlanContext,
  blockers: readonly PlanBlocker[] = [],
): string | null {
  if (nothingToSolve.has(code)) return null
  // The same commit would be read from the stored copy again.
  if (code === unreadableSnapshot && context !== 'closed-run')
    return 'Push a new commit to the branch. If a manifest has a field that vPole no longer supports, the next run names it.'
  // The same commit is refused again. A closed source takes no other commit.
  if (code === 'destination-not-created' && context !== 'closed-run')
    return 'First commit only the destination and apply it. Then adopt the policy with a second commit.'
  if (code === adoptionPlacement && context !== 'closed-run')
    return 'First adopt it where it is: write its current resource group and isolation scope in the manifest. Then move it with a second commit.'
  // Two such resources can need each other, so one adoption after the other does not always work.
  if (code === adoptionRequired && context !== 'closed-run' && context !== 'unfinished-run')
    return 'Use the task “Apply the branch”, or “Adopt existing resources” with every resource that the plan names. If a field of the manifest cannot be changed after the creation, write its current value first, adopt, and change it with a second commit.'
  if (code === newNameInUse)
    return 'Choose a free name, or remove the other resource first, in a plan of its own. To swap two names, use a free name in between, with two plans.'
  // A synchronization keeps the same resources again. The step of the blocker says which plan helps.
  if (
    (context === 'run' || context === 'paused-run') &&
    blockers.some(({ managedBy }) => managedBy === 'ThisSourceKept')
  )
    return 'This was the state when the run ended.'
  switch (context) {
    case 'preview':
      return 'Then choose “Show plan” again.'
    case 'run':
      return 'This was the state when the run ended. Choose “Sync now” to make a new plan.'
    case 'confirmed-run':
      return 'This was the state when the run ended. To try again, make a new plan.'
    case 'paused-run':
      return 'This was the state when the run ended. Choose “Resume syncing” to make a new plan.'
    case 'closed-run':
      return 'This was the state when the run ended.'
    case 'unfinished-run':
      return 'The run has not ended. vPole tries again.'
  }
}

export const isError = (code: string) => !nothingToSolve.has(code)

/** Who manages a blocker, and what has to happen to it first. */
export function blockerTexts({ resource, managedBy, presence }: PlanBlocker) {
  if (presence === 'Deleting')
    return { state: 'already being deleted', step: 'Wait until the deletion ends.' }
  // Only a connection is suspended, and a source cannot adopt it then.
  if (presence === 'Suspended' && managedBy === 'Manual')
    return {
      state: 'suspended until a deleted resource is restored',
      step: 'Delete it first. Then this plan can go on.',
    }
  switch (managedBy) {
    case 'Manual':
      return {
        state: 'not managed by Git',
        step: canAdoptManual(resource.kind)
          ? 'Delete it first. Or adopt it into this source, so that one plan can include both.'
          : 'Delete it first.',
      }
    case 'AnotherSource':
      return { state: 'managed by another source', step: 'Remove it in that source first.' }
    case 'ThisSourceDeclared':
      return {
        state: 'still declared in this source',
        step: 'Remove its declaration from this source too.',
      }
    case 'ThisSourceRemoved':
      return {
        state: 'no longer declared in this source',
        step: 'Remove it first, in a plan of its own.',
      }
    case 'ThisSourceKept':
      return {
        state: 'no longer declared in this source, and the plan keeps it',
        step: 'Make a plan with the task “Apply the branch” and choose “Remove them”. It removes every resource of this source whose manifest is gone.',
      }
  }
}
