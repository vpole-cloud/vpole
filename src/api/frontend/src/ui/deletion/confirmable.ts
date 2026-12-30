// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { DeletionPlan } from '../../data/deletionPlan'
import type { DeletionPlanRead } from './DeletionQuestion'

/** The plan that the button confirms: the one on the screen, and only when nothing is missing for it. */
export const confirmable = (read: DeletionPlanRead, typedName: string): DeletionPlan | null =>
  read.status === 'ready' &&
  !read.plan.blockers.length &&
  (!read.plan.nameRequired || typedName === read.plan.resource.name)
    ? read.plan
    : null

export const isBlocked = (read: DeletionPlanRead) =>
  read.status === 'ready' && read.plan.blockers.length > 0
