// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Notice } from '../../ui/components'
import { runContext } from './blockedPlan'
import { BlockedPlanMessage } from './BlockedPlanMessage'
import { safeCode } from './model'
import type { GitOpsRun } from './types'

/** Why a run stopped: a place in a manifest, or the reason that vPole gave for the plan. */
export function RunDiagnostics({ run }: { run: GitOpsRun }) {
  return run.diagnostics.map((item, index) =>
    item.file === null ? (
      <BlockedPlanMessage key={index} reason={item} context={runContext(run)} />
    ) : (
      <Notice key={index} tone="error" announce={false}>
        {safeCode(item.code)}
        {item.file ? ` · ${item.file}` : ''}
        {item.document !== null ? ` · document ${item.document}` : ''}
        {item.field ? ` · ${item.field}` : ''}
      </Notice>
    ),
  )
}
