// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { SourceBuildJob } from '../../types'
import type { StatusTone } from '../../ui/components'
import type { WebServiceRelease } from './types'

export const buildTone = (status: SourceBuildJob['state']['status']): StatusTone =>
  status === 'failed' ? 'danger' : status === 'succeeded' ? 'done' : 'info'

export const releaseTone = (outcome: WebServiceRelease['outcome']): StatusTone =>
  outcome.includes('Failed')
    ? 'danger'
    : outcome === 'Succeeded'
      ? 'done'
      : outcome === 'Superseded'
        ? 'neutral'
        : 'info'
