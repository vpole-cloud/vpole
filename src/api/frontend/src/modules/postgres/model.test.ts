// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { afterEach, expect, it, vi } from 'vitest'
import { relativeTime } from '../../ui/relativeTime'
import { generatePassword } from './password'
import { reliabilityOf } from './reliability'

afterEach(() => vi.restoreAllMocks())

it('generates 24 letters and digits, another password each time', () => {
  const passwords = Array.from({ length: 200 }, () => generatePassword())
  for (const password of passwords) expect(password).toMatch(/^[A-Za-z0-9]{24}$/)
  expect(new Set(passwords).size).toBe(passwords.length)
  expect(new Set(passwords.join('')).size).toBe(62)
})

it('skips the bytes that would favor the first letters', () => {
  // 256 is not a multiple of 62: without the limit, 248 to 255 would give "A" to "H" once more.
  const bytes = vi.spyOn(crypto, 'getRandomValues')
  bytes.mockImplementationOnce((array) => (array as unknown as Uint8Array).fill(250) && array)
  bytes.mockImplementationOnce((array) => (array as unknown as Uint8Array).fill(61) && array)
  expect(generatePassword(4)).toBe('9999')
})

it('derives the reliability from the two values of the API', () => {
  const of = (instances: number, replicationMode: 'Asynchronous' | 'SynchronousHa') =>
    reliabilityOf({ instances, replicationMode })
  expect(of(1, 'Asynchronous')).toBe('One')
  expect(of(3, 'SynchronousHa')).toBe('High')
  expect(of(3, 'Asynchronous')).toBe('Custom')
  expect(of(5, 'SynchronousHa')).toBe('Custom')
})

it('says how long ago something happened', () => {
  const now = Date.UTC(2026, 0, 10)
  const ago = (milliseconds: number) => relativeTime(now - milliseconds, now)
  expect(ago(-5000)).toBe('just now')
  expect(ago(59000)).toBe('just now')
  expect(ago(60000)).toBe('1 minute ago')
  expect(ago(3 * 3600000)).toBe('3 hours ago')
  expect(ago(50 * 3600000)).toBe('2 days ago')
})
