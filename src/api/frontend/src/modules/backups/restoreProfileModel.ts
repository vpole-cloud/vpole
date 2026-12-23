// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ArchiveComputeProfile, ArchiveStorageProfile } from './types'

interface ProfileOption {
  id: string
  label: string
}

export interface RestoreProfileChoice {
  originalId: string
  original: string
  originalUnavailable: boolean
  /** Null until the available profiles are known. */
  options: ProfileOption[] | null
  error: string
  /** The profile that the restored resource gets; empty while a choice is missing. */
  selectedId: string
  /** What the confirmation shows. */
  selected: string
  /** The value for the request; undefined keeps the archive's original profile. */
  requestedId: string | undefined
  ready: boolean
}

export const computeProfileLabel = (profile: Omit<ArchiveComputeProfile, 'id'>) =>
  `${profile.name} · ${profile.cpuMillis} mCPU · ${profile.memoryMi} MiB`

export const storageProfileLabel = (profile: Omit<ArchiveStorageProfile, 'id'>) =>
  `${profile.name} · ${profile.mediaType} · ${profile.performanceTier}`

/**
 * Keeps the original profile while it is available and otherwise requires a choice. When the available
 * profiles cannot be read, the original is requested and the server decides whether it can be used.
 */
export function restoreProfileChoice(
  original: ProfileOption | undefined,
  options: ProfileOption[] | null,
  error: string,
  chosenId: string,
): RestoreProfileChoice {
  const originalId = original?.id ?? ''
  const selected = options?.find((item) => item.id === (chosenId || originalId))
  const unknown = !options && Boolean(error)
  return {
    originalId,
    original: original?.label ?? '',
    originalUnavailable: Boolean(options && !options.some((item) => item.id === originalId)),
    options,
    error,
    selectedId: selected?.id ?? '',
    selected: selected?.label ?? (unknown ? (original?.label ?? '') : ''),
    requestedId: selected && selected.id !== originalId ? selected.id : undefined,
    ready: Boolean(selected) || unknown,
  }
}
