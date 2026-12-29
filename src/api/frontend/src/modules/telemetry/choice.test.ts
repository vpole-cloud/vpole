// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { effectOnServices, everySignal, noSignal, problemsOf, signalsText } from './choice'

const part = (count: number, names: string[]) => ({
  count,
  first: names.map((name) => ({ resourceType: 'pole/web-service', resourceId: name, name })),
})
const services = {
  followDefault: part(12, ['checkout', 'storefront']),
  ownDestination: part(1, ['payments']),
  optedOut: part(2, ['reports', 'worker']),
}
const main = { id: 'main', destination: 'main-otlp', signals: everySignal }
const other = { id: 'other', destination: 'payments-otlp', signals: everySignal }
const hidden = { id: null, destination: 'a destination that is hidden', signals: everySignal }
const logs = { ...noSignal, logs: true }

it.each([
  [null, main, '12 services start to send data'],
  [main, other, '12 services send to payments-otlp instead of main-otlp'],
  [hidden, main, '12 services send to main-otlp instead of a destination that is hidden'],
  [main, { ...main, signals: logs }, '12 services send logs from now on'],
  [main, { ...main, signals: noSignal }, '12 services follow the default'],
  [main, main, '12 services follow the default'],
  [main, null, '12 services stop sending data'],
  [null, null, '12 services send nothing, as before'],
  [main, undefined, '12 services follow the default'],
])('says what a new default changes: %#', (before, after, expected) => {
  expect(effectOnServices(services, before, after)).toEqual([
    { title: expected, names: 'checkout, storefront, 10 more' },
    { title: '1 keeps its own destination', names: 'payments' },
    { title: '2 stay turned off', names: 'reports, worker' },
  ])
})

it('speaks of one service and of none', () => {
  const none = part(0, [])
  const effect = (count: number) =>
    effectOnServices(
      {
        followDefault: part(count, count ? ['checkout'] : []),
        ownDestination: none,
        optedOut: none,
      },
      main,
      other,
    )
  expect(effect(1)).toEqual([
    { title: '1 service sends to payments-otlp instead of main-otlp', names: 'checkout' },
  ])
  expect(effect(0)).toEqual([{ title: 'No service follows the default now', names: '' }])
})

it('names only the signals that the service can send', () => {
  const database = { ...everySignal, traces: false }
  expect(signalsText(everySignal, everySignal)).toBe('Logs, metrics and traces')
  expect(signalsText(everySignal, database)).toBe('Logs and metrics')
  expect(signalsText(logs, everySignal)).toBe('Logs, no metrics and no traces')
  expect(signalsText({ ...noSignal, traces: true }, database)).toBe('None')
})

it('asks for a destination and a signal only when data is sent', () => {
  const choice = { target: 'destination' as const, destinationId: '', signals: noSignal }
  expect(problemsOf(choice, [])).toEqual({
    destination: 'Select a destination.',
    signals: 'Select at least one.',
  })
  expect(problemsOf({ ...choice, target: 'group' }, [])).toEqual({})
  expect(problemsOf({ ...choice, destinationId: 'main', signals: logs }, []).destination).toContain(
    'does not allow',
  )
  expect(
    Object.values(
      problemsOf({ ...choice, destinationId: 'main', signals: logs }, [{ id: 'main' }]),
    ).filter(Boolean),
  ).toEqual([])
})
