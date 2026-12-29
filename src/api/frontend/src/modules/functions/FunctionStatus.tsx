// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { StatusBadge } from '../../ui/components'
import { functionStatuses } from './model'
import type { FunctionApp } from './types'

export function FunctionStatus({ status }: Pick<FunctionApp, 'status'>) {
  const { label, tone } = functionStatuses[status]
  return <StatusBadge tone={tone}>{label}</StatusBadge>
}
