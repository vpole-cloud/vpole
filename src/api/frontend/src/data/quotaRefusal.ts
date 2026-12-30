// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../api/transport'

const quotas: Record<string, { name: string; unit: string }> = {
  CpuMillis: { name: 'CPU', unit: 'mCPU' },
  MemoryMi: { name: 'memory', unit: 'MiB' },
  WorkloadInstances: { name: 'instances', unit: 'instances' },
  StorageGb: { name: 'storage', unit: 'GiB' },
  PostgresClusterCount: { name: 'PostgreSQL databases', unit: 'databases' },
  RedisServiceCount: { name: 'Redis services', unit: 'services' },
  FunctionAppCount: { name: 'functions', unit: 'functions' },
  SeaweedFSServiceCount: { name: 'SeaweedFS instances', unit: 'instances' },
}

/**
 * Says at a field why a quota refused it. `keys` are the quotas that the field decides about. The server
 * does not say how much is in use, because that covers groups which the reader may not see.
 *
 * `asked` says what the server refused: for a new resource it names all that the resource needs, and for a
 * `change` of an existing one only what comes on top.
 */
export function quotaRefusal(
  error: unknown,
  keys: readonly string[],
  asked: 'new' | 'change' = 'new',
): string {
  const refusal = error instanceof ApiError ? error.quota : undefined
  if (!refusal || !keys.includes(refusal.key)) return ''
  const { name, unit } = quotas[refusal.key] ?? { name: refusal.key, unit: '' }
  const amount = (value: number) => `${value} ${value === 1 ? unit.replace(/s$/, '') : unit}`.trim()
  return `This needs ${amount(refusal.requested)}${asked === 'change' ? ' more than now' : ''}. The tenant quota for ${name} is ${amount(refusal.limit)}, and other resources may already use a part of it.`
}
