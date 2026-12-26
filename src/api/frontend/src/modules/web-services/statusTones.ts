// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { SourceBuildJob } from '../../types'
import type { StatusTone } from '../../ui/components'

export const buildTone = (status: SourceBuildJob['state']['status']): StatusTone =>
  status === 'failed' ? 'danger' : status === 'succeeded' ? 'done' : 'info'
