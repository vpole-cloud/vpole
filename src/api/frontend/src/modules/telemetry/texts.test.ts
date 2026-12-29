// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { isOld, reasonTexts, textsOf } from './texts'

describe('words for the delivery', () => {
  it('asks for credentials when a destination without headers rejects them', () => {
    expect(textsOf('CredentialsRejected', false).action).toBe('edit')
    expect(textsOf('CredentialsRejected', true).action).toBe('open-secret')
    expect(textsOf('NoAnswer', false)).toBe(reasonTexts.NoAnswer)
  })

  it('calls a state old after ten minutes without a check', () => {
    const now = Date.parse('2026-12-29T12:00:00Z')
    const at = (checkedAtUtc: string | null) => ({ state: 'Delivering' as const, checkedAtUtc })
    expect(isOld(at('2026-12-29T11:51:00Z'), now)).toBe(false)
    expect(isOld(at('2026-12-29T11:49:00Z'), now)).toBe(true)
    expect(isOld(at(null), now)).toBe(false)
    expect(isOld({ state: 'NotUsed', checkedAtUtc: '2026-12-29T11:00:00Z' }, now)).toBe(false)
  })
})
