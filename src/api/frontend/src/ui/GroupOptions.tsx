// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceGroup } from '../types'

/**
 * The groups a create form offers. A selected group that is no longer offered, for example after its
 * permission was removed, stays visible as unavailable, so the select never shows another group than
 * the form holds and the user can choose a new one.
 */
export function GroupOptions({
  groups,
  selected,
}: {
  groups: readonly Pick<ResourceGroup, 'id' | 'name'>[]
  selected: string
}) {
  return (
    <>
      {!groups.length && !selected && <option value="">No available groups</option>}
      {selected && !groups.some((group) => group.id === selected) && (
        <option value={selected} disabled>
          Selected group is no longer available
        </option>
      )}
      {groups.map((group) => (
        <option key={group.id} value={group.id}>
          {group.name}
        </option>
      ))}
    </>
  )
}
