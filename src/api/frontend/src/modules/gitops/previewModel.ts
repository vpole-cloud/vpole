// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { backupPlanWarnings } from '../backups/texts'
import { fetchPreview, type GitOpsApi } from './api'
import { safeCode } from './model'
import type { GitOpsPreview, GitOpsSource, LifecycleAction, PreviewAction } from './types'

export interface ReviewedPreview {
  preview: GitOpsPreview
  actions: PreviewAction[]
}
const actionKeys: Record<
  LifecycleAction,
  'apply' | 'adopt' | 'remove' | 'replace' | 'retain' | 'detach'
> = {
  Apply: 'apply',
  Adopt: 'adopt',
  Remove: 'remove',
  Replace: 'replace',
  Retain: 'retain',
  Detach: 'detach',
}
const incomplete = () =>
  new ApiError(
    'The whole plan could not be loaded in one state. Try again.',
    409,
    {},
    'gitops.preview-incomplete',
  )
const canonical = (value: unknown): string =>
  JSON.stringify(value, (_key, item: unknown) =>
    item !== null && typeof item === 'object' && !Array.isArray(item)
      ? Object.fromEntries(Object.entries(item).sort(([a], [b]) => a.localeCompare(b)))
      : item,
  )
export function previewStamp(preview: GitOpsPreview) {
  return canonical({
    id: preview.id,
    revision: preview.revision,
    sourceRevision: preview.sourceRevision,
    inventoryRevision: preview.inventoryRevision,
    intent: preview.intent,
    state: preview.state,
    commit: preview.commit,
    createdAtUtc: preview.createdAtUtc,
    runId: preview.runId,
    input: preview.input,
    summary: preview.summary,
  })
}
export function validatePreviewPages(pages: readonly GitOpsPreview[]): ReviewedPreview {
  const first = pages[0]
  if (
    !first ||
    first.actions.page !== 1 ||
    !Number.isSafeInteger(first.actions.total) ||
    first.actions.total < 0 ||
    first.summary.total !== first.actions.total ||
    !Number.isSafeInteger(first.actions.pageSize) ||
    first.actions.pageSize < 1 ||
    first.actions.pageSize > 200
  )
    throw incomplete()
  if (new Set(first.summary.warnings).size !== first.summary.warnings.length) throw incomplete()
  const stamp = previewStamp(first)
  const actions: PreviewAction[] = []
  for (const [index, page] of pages.entries()) {
    if (
      previewStamp(page) !== stamp ||
      page.actions.page !== index + 1 ||
      page.actions.pageSize !== first.actions.pageSize ||
      page.actions.total !== first.actions.total ||
      page.actions.items.length !==
        Math.min(
          page.actions.pageSize,
          Math.max(0, page.actions.total - index * page.actions.pageSize),
        ) ||
      (page.actions.items.length === 0 && page.actions.hasMore)
    )
      throw incomplete()
    actions.push(...page.actions.items)
    if (
      actions.length > first.actions.total ||
      page.actions.hasMore !== actions.length < first.actions.total
    )
      throw incomplete()
    if (index < pages.length - 1 && !page.actions.hasMore) throw incomplete()
  }
  if (pages.at(-1)?.actions.hasMore || actions.length !== first.actions.total) throw incomplete()
  const ids = new Set(actions.map((action) => action.id))
  if (
    ids.size !== actions.length ||
    actions.some((action) => action.dependencies.some((id) => !ids.has(id) || id === action.id))
  )
    throw incomplete()
  const counts = { apply: 0, adopt: 0, remove: 0, replace: 0, retain: 0, detach: 0 }
  for (const action of actions) {
    const key = actionKeys[action.action]
    if (!key) throw incomplete()
    counts[key]++
  }
  if (
    Object.entries(counts).some(
      ([key, count]) => first.summary[key as keyof typeof counts] !== count,
    )
  )
    throw incomplete()
  const warnings = [...new Set(actions.flatMap((action) => action.warnings))].sort()
  if (canonical(warnings) !== canonical([...new Set(first.summary.warnings)].sort()))
    throw incomplete()
  return { preview: first, actions }
}
export async function loadReviewedPreview(
  api: GitOpsApi,
  sourceId: string,
  previewId: string,
  signal: AbortSignal,
): Promise<ReviewedPreview> {
  const pages: GitOpsPreview[] = []
  let page = 1
  do {
    signal.throwIfAborted()
    const current = await fetchPreview(api, { sourceId, previewId, page }, signal)
    signal.throwIfAborted()
    if (
      !Number.isSafeInteger(current.actions.total) ||
      current.actions.total < 0 ||
      !Number.isSafeInteger(current.actions.pageSize) ||
      current.actions.pageSize < 1 ||
      current.actions.pageSize > 200 ||
      current.actions.items.length !==
        Math.min(
          current.actions.pageSize,
          Math.max(0, current.actions.total - (page - 1) * current.actions.pageSize),
        ) ||
      current.id !== previewId ||
      current.actions.page !== page ||
      (current.actions.items.length === 0 && current.actions.hasMore)
    )
      throw incomplete()
    if (pages[0] && previewStamp(current) !== previewStamp(pages[0])) throw incomplete()
    pages.push(current)
    if (!current.actions.hasMore) break
    if (
      pages.reduce((count, item) => count + item.actions.items.length, 0) >= current.actions.total
    )
      throw incomplete()
    page++
  } while (pages.at(-1)?.actions.hasMore)
  return validatePreviewPages(pages)
}
export const approvalMatchesSource = (source: GitOpsSource, preview: GitOpsPreview) =>
  source.revision === preview.sourceRevision &&
  source.inventory.revision === preview.inventoryRevision
export const previewActivityAllowed = (source: GitOpsSource, intent: string) =>
  source.activity === 'Active' ||
  source.activity === 'Paused' ||
  (source.activity === 'Detaching' && intent === 'Detach')
export const needsDataLossAcknowledgment = (preview: GitOpsPreview) =>
  preview.summary.warnings.includes('DataMayBeLost') ||
  preview.summary.warnings.includes('ProtectedData')
/** The resources whose data a plan can destroy; the approval names them. */
export const dataLossActions = (actions: readonly PreviewAction[]) =>
  actions.filter(({ warnings: codes }) =>
    codes.some((code) => code === 'DataMayBeLost' || code === 'ProtectedData'),
  )
const erasureWarnings = ['ReplacementWaitsForErasure', 'PlanWaitsForErasure']
/** The removals that the rest of a plan waits for, because their data is kept for a while. */
export const erasuresToWaitFor = (actions: readonly PreviewAction[]) =>
  actions.flatMap(({ id, resource, erasure, warnings: codes }) =>
    erasure && codes.some((code) => erasureWarnings.includes(code))
      ? [{ id, resource, erasure }]
      : [],
  )
const warnings: Record<string, string> = {
  ProtectedData: 'The plan affects protected data.',
  DataMayBeLost: 'Stored data may be permanently lost.',
  NoAutomaticDataMigration: 'No automatic data migration, backup or restore is performed.',
  IdentityWillChange: 'Replacement creates a new resource identity.',
  Downtime: 'Replacement may interrupt availability.',
  ReplacementWaitsForErasure:
    'The old one stops at once, and the new one starts only after the old one is erased. Until then there is none.',
  PlanWaitsForErasure: 'The rest of this plan waits until its data is erased.',
  RedisDataRetainedUntilDeletionDeadline:
    'Redis keeps its data until the deletion deadline, then erases it.',
  RedisPersistentVolumeClaimsDeleted: 'The erasure deletes the volume of Redis.',
  PersistentVolumeReclaimPolicyDeterminesDataRetention:
    'Underlying volume retention also depends on the storage class reclaim policy.',
  SeaweedFSDataRetainedUntilDeletionDeadline:
    'SeaweedFS keeps the data until the configured deletion deadline, then purges it.',
  SeaweedFSPurgeDeletesBucketsAndVolumes:
    'SeaweedFS purge deletes every bucket and the instance volumes.',
  SecretStoredVersionsDeleted: 'Stored Secret versions are deleted.',
  ReplacementSecretValuesRequired: 'A replacement Secret requires new values supplied outside Git.',
  ReplacementWaitsForErasure:
    'The old resource stops at once. The new one starts only after the old one is erased, up to seven days later by default, and until then there is none. To go on sooner, open the deleted resource and choose “Erase now”.',
  PostgresDataRetainedUntilDeletionDeadline:
    'PostgreSQL keeps its data until the deletion deadline, then erases it.',
  PostgresOperatorManagesStorageCleanup:
    'The erasure deletes the PostgreSQL cluster, and its operator then deletes the volumes.',
  PostgresReplacementRequiresBootstrap:
    'A replacement PostgreSQL cluster requires a new authorized bootstrap.',
  ...backupPlanWarnings,
}
export const warningDescription = (code: string) =>
  warnings[code] ?? `Additional provider warning: ${safeCode(code)}.`
