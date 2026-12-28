// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ObservedPods } from '../modules/operations/useObservedPods'
import { Facts, type Fact } from './Facts'
import { RunningCount, RunningInstances } from './RunningInstances'

/** What runs of a resource now, and the facts that belong to it. */
export function RunningNow({
  pods,
  facts,
  counted = false,
}: {
  pods: ObservedPods
  facts: Fact[]
  /** The operator reports only how many pods run. */
  counted?: boolean
}) {
  return (
    <section className="panel" aria-label="Running now">
      <h2 className="panel__title">Running now</h2>
      {counted ? <RunningCount pods={pods} /> : <RunningInstances pods={pods} />}
      <Facts facts={facts} />
    </section>
  )
}
