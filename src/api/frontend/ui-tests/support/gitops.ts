// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { gitOpsSourceFixture } from '../../src/modules/gitops/testFixtures'
import type { GitOpsSource } from '../../src/modules/gitops/types'

export const gitOpsSource = (id: string, changes: Partial<GitOpsSource> = {}): GitOpsSource => ({
  ...gitOpsSourceFixture,
  id,
  latestRun: { ...gitOpsSourceFixture.latestRun!, sourceId: id },
  ...changes,
})
