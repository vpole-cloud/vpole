// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** These two take the place of an ID and name the list and the creation page of a view. */
export const catalogId = 'catalog'
export const createId = 'create'

export const validResourceId = (id: string) =>
  id.length > 0 && id.length <= 128 && [...id].every((character) => character.charCodeAt(0) >= 32)
