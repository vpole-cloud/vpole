// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../api/transport'

const quotas: Record<string, { name: string; unit: string }> = {
  CpuMillis: { name: 'CPU', unit: 'mCPU' },
  MemoryMi: { name: 'memory', unit: 'MiB' },
  WorkloadInstances: { name: 'instances', unit: 'instances' },
  PostgresClusterCount: { name: 'PostgreSQL databases', unit: 'databases' },
}

/**
 * Says at a field why a quota refused it. `keys` are the quotas that the field decides about. The server
 * does not say how much is in use, because that covers groups which the reader may not see.
 */
export function quotaRefusal(error: unknown, keys: readonly string[]): string {
  const refusal = error instanceof ApiError ? error.quota : undefined
  if (!refusal || !keys.includes(refusal.key)) return ''
  const { name, unit } = quotas[refusal.key] ?? { name: refusal.key, unit: '' }
  const amount = (value: number) => `${value} ${unit}`.trim()
  return `This needs ${amount(refusal.requested)}. The tenant quota for ${name} is ${amount(refusal.limit)}, and other resources may already use a part of it.`
}
