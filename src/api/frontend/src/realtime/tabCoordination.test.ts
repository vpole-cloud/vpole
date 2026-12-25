// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { createQueryClient } from '../data/querySession'
import { FakeConnection } from '../test/fakeRealtimeConnection'
import { RealtimeController, type CoordinationMessage } from './controller'

const sessionLifetime = 300000
interface Tab {
  controller: RealtimeController
  connections: FakeConnection[]
  bootstraps: number[]
  hide: () => void
}
let tabs: Tab[]
let started: number
beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-12-25T10:00:00Z'))
  started = Date.now()
  tabs = []
})
afterEach(() => {
  tabs.forEach((tab) => tab.controller.dispose())
  vi.useRealTimers()
})

// Tabs of one browser share the session cookie and see each other's messages, except when hidden.
function openTab(): Tab {
  const connections: FakeConnection[] = []
  const bootstraps: number[] = []
  const controller = new RealtimeController(
    {
      identity: 'account',
      id: String(tabs.length),
      client: createQueryClient(),
      isActive: () => true,
    },
    'api',
    {
      bootstrap: async () => {
        bootstraps.push((Date.now() - started) / 1000)
        return { expiresAtUtc: new Date(Date.now() + sessionLifetime).toISOString() }
      },
      revoke: async () => {},
      connection: () => {
        const connection = new FakeConnection()
        connections.push(connection)
        return connection
      },
      broadcast: (message) =>
        tabs.filter((other) => other !== tab).forEach((other) => other.controller.receive(message)),
    },
  )
  const tab: Tab = {
    controller,
    connections,
    bootstraps,
    hide: () => {
      controller.dispose()
      tabs = tabs.filter((other) => other !== tab)
    },
  }
  tabs.push(tab)
  return tab
}
const seconds = (value: number) => vi.advanceTimersByTimeAsync(value * 1000)

it('lets only the tab that renewed renew again while it stays visible', async () => {
  const first = openTab()
  const second = openTab()
  await first.controller.renew()
  await seconds(0)
  await seconds(900)
  expect(first.bootstraps).toEqual([0, 290, 580, 870])
  expect(second.bootstraps).toEqual([])
  expect(second.controller.status).toBe('connected')
  // Each renewal replaces the connection of every tab once.
  expect(second.connections).toHaveLength(4)
})

it('renews in another visible tab before the shared session ends when the renewing tab is hidden', async () => {
  const first = openTab()
  const second = openTab()
  await first.controller.renew()
  await seconds(60)
  first.hide()
  await seconds(230)
  expect(second.bootstraps).toEqual([])
  await seconds(9)
  expect(second.bootstraps).toHaveLength(1)
  expect(second.bootstraps[0]).toBeGreaterThanOrEqual(295)
  // From now on it is the renewing tab.
  await seconds(300)
  expect(second.bootstraps).toHaveLength(2)
  expect(first.bootstraps).toEqual([0])
})

it('settles when several visible tabs lose the renewing tab at once', async () => {
  const first = openTab()
  const others = [openTab(), openTab(), openTab()]
  await first.controller.renew()
  await seconds(60)
  first.hide()
  const connected = () => others.reduce((sum, tab) => sum + tab.connections.length, 0)
  const before = connected()
  await seconds(250)
  const renewals = others.flatMap((tab) => tab.bootstraps)
  expect(renewals.length).toBeGreaterThanOrEqual(1)
  expect(renewals.length).toBeLessThanOrEqual(others.length)
  // Every renewal can replace the connection of each tab once, but nothing answers a message.
  expect(connected() - before).toBeLessThanOrEqual(renewals.length * others.length)
  const settled = connected()
  await seconds(200)
  expect(connected()).toBe(settled)
  expect(others.map((tab) => tab.controller.status)).toEqual(Array(3).fill('connected'))
})

it.each([undefined, '', 'soon', '2026-12-25T09:59:00Z', '2026-12-25T10:00:05Z'])(
  'plans no renewal for a missing, unreadable or nearly past end (%s)',
  async (expiresAtUtc) => {
    const tab = openTab()
    tab.controller.receive({ type: 'renewed', expiresAtUtc })
    await seconds(900)
    expect(tab.controller.status).toBe('connected')
    expect(tab.connections).toHaveLength(1)
    expect(tab.bootstraps).toEqual([])
  },
)

it('keeps one planned renewal, for the end in the latest message', async () => {
  const tab = openTab()
  const renewed = (end: number): CoordinationMessage => ({
    type: 'renewed',
    expiresAtUtc: new Date(started + end * 1000).toISOString(),
  })
  tab.controller.receive(renewed(100))
  await seconds(50)
  tab.controller.receive(renewed(200))
  await seconds(140)
  expect(tab.bootstraps).toEqual([])
  await seconds(9)
  expect(tab.bootstraps).toHaveLength(1)
})

it('cancels the planned renewal when the session is revoked or the tab is hidden', async () => {
  const first = openTab()
  const revoked = openTab()
  const hidden = openTab()
  await first.controller.renew()
  await seconds(60)
  hidden.hide()
  revoked.controller.receive({ type: 'session-revoked' })
  first.hide()
  await seconds(900)
  expect(revoked.controller.status).toBe('offline')
  expect(revoked.bootstraps).toEqual([])
  expect(hidden.bootstraps).toEqual([])
})
