// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const secretType = 'pole/secret'
export const secretSections = ['overview', 'rotate', 'bindings', 'projections', 'activity'] as const
export type SecretSection = (typeof secretSections)[number]
