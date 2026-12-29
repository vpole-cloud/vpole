// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TelemetryDestination } from './types'

const list = new Intl.ListFormat('en')

/** Who uses a destination, for a list. Null when only groups that the reader may not see do. */
export function usageText(
  usage: NonNullable<TelemetryDestination['usedBy']>,
  groupName: (id: string) => string | undefined,
) {
  const { groupDefaults, firstGroupIds, resources, hiddenUsers } = usage
  const names = firstGroupIds.flatMap((id) => groupName(id) ?? [])
  const visible = [
    groupDefaults > 0 &&
      `Default of ${names.length === groupDefaults ? list.format(names) : `${groupDefaults} ${groupDefaults === 1 ? 'group' : 'groups'}`}`,
    resources > 0 && `${resources} ${resources === 1 ? 'service' : 'services'}`,
  ].filter(Boolean)
  if (!visible.length) return hiddenUsers ? null : 'Nothing yet'
  return visible.join(', ') + (hiddenUsers ? ', and groups that you cannot see' : '')
}
export const isUsed = (usage: TelemetryDestination['usedBy']) =>
  Boolean(usage && (usage.groupDefaults || usage.resources || usage.hiddenUsers))
