// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { nobodyKnown, peopleIn, personNames } from './people'
import type { PlatformAuditRecord } from './types'

const by = (userId: string, email: string | null): PlatformAuditRecord => ({
  id: userId,
  actionId: 'pole/x.y',
  occurredAtUtc: '2026-12-20T10:00:00Z',
  actor: { kind: 'User', userId, email },
  subjects: [],
  changes: [],
  requestContext: null,
})
const ada = { userId: 'a', email: 'ada@example.com' }
const otherAda = { userId: 'b', email: 'Ada@partner.example' }

it('shortens an address only when the part before @ means one person', () => {
  const records = [by('a', ada.email)]
  expect(personNames({ items: [ada], complete: true }, records).person(ada)).toBe('ada')
  // The other person has no record on the page, so the page alone would hide who acted.
  expect(personNames({ items: [ada, otherAda], complete: true }, records).person(ada)).toBe(
    ada.email,
  )
})

it('counts a former member whose record is on the page', () => {
  const records = [by('a', ada.email), by('b', otherAda.email)]
  expect(personNames({ items: [ada], complete: true }, records).person(ada)).toBe(ada.email)
})

it('keeps addresses whole while the list of people is loading, failed or cut', () => {
  expect(personNames(nobodyKnown, [by('a', ada.email)]).person(ada)).toBe(ada.email)
  expect(personNames({ items: [ada], complete: false }, []).person(ada)).toBe(ada.email)
})

it('treats an empty address as unknown', () => {
  const names = personNames({ items: [{ userId: 'x', email: '' }], complete: false }, [])
  expect(names.emailOf('x')).toBeUndefined()
  expect(names.person({ userId: 'x', email: null })).toBe('A person without a recorded name')
})

it('does not invent a name for a person whom nothing names', () => {
  expect(personNames(nobodyKnown, []).person({ userId: 'x', email: null })).toBe(
    'A person without a recorded name',
  )
})

it('collects each person of the records once, with the newest address', () => {
  expect(peopleIn([by('a', 'new@example.com'), by('a', 'old@example.com'), by('c', null)])).toEqual(
    [{ userId: 'a', email: 'new@example.com' }],
  )
})
