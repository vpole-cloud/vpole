// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, validationMessage } from '../api/transport'
import { quotaRefusal } from './quotaRefusal'

/** Why the server refused one field, or ''. `quotas` are the quotas that the field decides about. */
export function fieldRefusal(
  error: unknown,
  field: string,
  quotas: readonly string[] = [],
  asked: 'new' | 'change' = 'new',
) {
  const unavailable =
    error instanceof ApiError &&
    error.code?.endsWith('.reference-unavailable') &&
    String(error.problem?.field).toLowerCase() === field.toLowerCase()
  return (
    validationMessage(error, field) ||
    quotaRefusal(error, quotas, asked) ||
    (unavailable ? 'This choice is not available any more. Select another one.' : '')
  )
}

/** The quotas that a compute profile decides about. */
export const computeQuotas = ['CpuMillis', 'MemoryMi']
