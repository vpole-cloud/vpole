// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AuditActor, PlatformAuditRecord } from './types'

export interface Person {
  userId: string
  email: string
}
/** The people of a tenant or of the installation, as far as they are known. */
export interface People {
  items: readonly Person[]
  /** False while the list is loading, after it failed and when it was cut. */
  complete: boolean
}
export const nobodyKnown: People = { items: [], complete: false }

const localPart = (email: string) => email.slice(0, email.lastIndexOf('@')).toLowerCase()

const userOf = (actor: AuditActor) =>
  actor.kind === 'User' ? actor : actor.kind === 'Automation' ? actor.requestedBy : null

/** Everybody who acted in the records, with the email that the newest record holds. */
export function peopleIn(records: readonly PlatformAuditRecord[]): Person[] {
  const found = new Map<string, Person>()
  for (const { actor } of records) {
    const user = userOf(actor)
    if (user?.email && !found.has(user.userId))
      found.set(user.userId, { userId: user.userId, email: user.email })
  }
  return [...found.values()]
}

/**
 * How to call a person: the part before `@`, or the whole address when it could mean somebody else.
 * Without a complete list of people nobody knows whether it could, so the address stays whole.
 */
export function personNames(
  { items, complete }: People,
  records: readonly Pick<PlatformAuditRecord, 'actor'>[],
) {
  const addresses = new Map<string, Set<string>>()
  for (const { actor } of records) {
    const email = userOf(actor)?.email
    if (email) add(email)
  }
  // An empty address names nobody.
  const named = items.filter(({ email }) => email)
  for (const { email } of named) add(email)
  function add(email: string) {
    const local = localPart(email)
    addresses.set(local, (addresses.get(local) ?? new Set()).add(email.toLowerCase()))
  }
  const emails = new Map(named.map((person) => [person.userId, person.email]))
  const name = (email: string) => {
    const at = email.lastIndexOf('@')
    return complete && at > 0 && addresses.get(localPart(email))?.size === 1
      ? email.slice(0, at)
      : email
  }
  return {
    emailOf: (userId: string) => emails.get(userId),
    person: (user: { userId: string; email: string | null }) => {
      const email = user.email || emails.get(user.userId)
      return email ? name(email) : 'A person without a recorded name'
    },
  }
}
