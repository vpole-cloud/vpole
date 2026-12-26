// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Notice } from '../../ui/components'
import { manifestSentence, runContext } from './blockedPlan'
import { BlockedPlanMessage } from './BlockedPlanMessage'
import { safeCode } from './model'
import type { GitOpsRun, SourceActivity } from './types'

/** Why a run stopped: a place in a manifest, or the reason that vPole gave for the plan. */
export function RunDiagnostics({ run, activity }: { run: GitOpsRun; activity: SourceActivity }) {
  return run.diagnostics.map((item, index) =>
    item.file === null ? (
      <BlockedPlanMessage key={index} reason={item} context={runContext(run, activity)} />
    ) : (
      <Notice key={index} tone="error" announce={false}>
        {manifestSentence(item.code) ?? safeCode(item.code)}
        {item.file ? ` · ${item.file}` : ''}
        {item.document !== null ? ` · document ${item.document}` : ''}
        {item.field ? ` · ${item.field}` : ''}
      </Notice>
    ),
  )
}
