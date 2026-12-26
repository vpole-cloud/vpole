// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AuditActorKind, TenantAuditFilter } from './types'

/** The filters and pages of an Activity page, as its address holds them. */
export interface ActivityAddress {
  who?: { kind: AuditActorKind; id?: string }
  /** The ID of a resource type. */
  resource?: string
  when?: When
  /** The cursor of every page up to this one. */
  after: readonly string[]
}
export type Period = '24h' | '7d'
/** A period until now, or whole days in the time zone of the reader, both included. */
export type When = { period: Period } | { from?: string; to?: string }

const kinds: Record<string, AuditActorKind> = {
  user: 'User',
  credential: 'Credential',
  automation: 'Automation',
  system: 'System',
}
const hours: Record<Period, number> = { '24h': 24, '7d': 7 * 24 }

/** The start of a day in the reader's time zone; null for anything else than a real `2026-12-31`. */
function startOfDay(day: string | null | undefined, later = 0): Date | null {
  const [, year, month, date] = /^(\d{4})-(\d{2})-(\d{2})$/.exec(day ?? '')?.map(Number) ?? []
  if (!year || !month || !date) return null
  const start = new Date(year, month - 1, date)
  if (start.getMonth() !== month - 1 || start.getDate() !== date) return null
  return new Date(year, month - 1, date + later)
}
/** Whether the days can be read: at least one is set, and they are in order. */
export function validDays({ from, to }: { from?: string; to?: string }) {
  const [start, end] = [startOfDay(from), startOfDay(to)]
  if ((from && !start) || (to && !end)) return false
  return start && end ? start <= end : Boolean(start ?? end)
}

export const whoValue = (who: ActivityAddress['who']) =>
  who ? who.kind.toLowerCase() + (who.id ? `:${who.id}` : '') : ''
export function readWho(value: string | null): ActivityAddress['who'] {
  const [, name = '', id = ''] = /^([a-z]+)(?::(.+))?$/.exec(value ?? '') ?? []
  if (!Object.hasOwn(kinds, name) || id.length > 256) return undefined
  // "Every person" is not a choice of the page, so nothing in the address would explain the result.
  if (name === 'user' && !id) return undefined
  return { kind: kinds[name], ...(id && { id }) }
}

/** What is not valid counts as not set, and the filters of the page show that. */
export function readActivity(search: string, resourceTypes: readonly string[]): ActivityAddress {
  const query = new URLSearchParams(search)
  const resource = query.get('resource') ?? ''
  const period = query.get('when') ?? ''
  const days = { from: query.get('from') ?? undefined, to: query.get('to') ?? undefined }
  return {
    who: readWho(query.get('who')),
    resource: resourceTypes.includes(resource) ? resource : undefined,
    when: Object.hasOwn(hours, period)
      ? { period: period as Period }
      : validDays(days)
        ? days
        : undefined,
    after: query.getAll('after'),
  }
}

export function activityQuery({ who, resource, when, after }: Partial<ActivityAddress>) {
  const query = new URLSearchParams()
  if (who) query.set('who', whoValue(who))
  if (resource) query.set('resource', resource)
  if (when && 'period' in when) query.set('when', when.period)
  else {
    if (when?.from) query.set('from', when.from)
    if (when?.to) query.set('to', when.to)
  }
  for (const cursor of after ?? []) query.append('after', cursor)
  return query
}

/** The filter of the API. A period ends now and starts before `openedAt`, which stays while it is shown. */
export function apiFilter(
  { who, resource, when }: Omit<ActivityAddress, 'after'>,
  openedAt: number,
): TenantAuditFilter {
  const [from, to] =
    when === undefined
      ? []
      : 'period' in when
        ? [new Date(openedAt - hours[when.period] * 3600000)]
        : [startOfDay(when.from), startOfDay(when.to, 1)]
  return {
    from: from?.toISOString(),
    to: to?.toISOString(),
    actorType: who?.kind,
    actorId: who?.id,
    subjectType: resource,
  }
}
