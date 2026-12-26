// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { Notice } from '../../ui/components'
import { newPlan, taskQuery } from './pages'
import { resourceCount } from './texts'
import type { GitOpsSource } from './types'

/** What waits for a person, in every section of the source. */
export function SourceNotices({
  source,
  item,
  canManage,
}: {
  source: GitOpsSource
  /** The run or plan that is open; its own page says the rest. */
  item?: string
  canManage: boolean
}) {
  const { navigation } = useAppServices()
  const { latestRun, inventory, activity, prune } = source
  const waiting =
    activity !== 'Detached' && latestRun?.status === 'AwaitingConfirmation'
      ? latestRun.lifecycle?.previewId
      : undefined
  if (waiting)
    return waiting === item ? null : (
      <Notice tone="warning">
        The latest commit needs an approval, because it deletes or replaces something. Nothing
        changes until then.{' '}
        <a href={navigation.href('gitops', source.id, 'plans', waiting)}>
          {canManage ? 'Review the plan' : 'See the plan'}
        </a>
      </Notice>
    )
  if (activity === 'Active' && prune === 'Retain' && inventory.pendingRemoval > 0 && !item)
    return (
      <Notice>
        {resourceCount(inventory.pendingRemoval)} {inventory.pendingRemoval === 1 ? 'is' : 'are'} no
        longer in the branch but still {inventory.pendingRemoval === 1 ? 'exists' : 'exist'},
        because this source keeps removed resources.{' '}
        {canManage && (
          <a href={navigation.href('gitops', source.id, 'plans', newPlan) + taskQuery('remove')}>
            Plan the removal
          </a>
        )}
      </Notice>
    )
  return null
}
