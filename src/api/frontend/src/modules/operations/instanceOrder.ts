// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** The order that gives an instance its number. Every page uses it, so "Instance 2" is the same pod everywhere. */
export const inInstanceOrder = <T extends { name: string }>(pods: readonly T[]) =>
  [...pods].sort((one, other) => one.name.localeCompare(other.name, 'en', { numeric: true }))
