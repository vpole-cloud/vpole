// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { RealtimeConnection } from '../realtime/connection'
import type { RealtimeChange, RealtimeCoverage, RealtimeSubscription } from '../realtime/types'

/**
 * Replaces `realtime/connection.ts` and `realtime/enabled.ts` in the ui-test build only (see
 * `vite.config.ts`). Realtime stays off unless a test enables it; the test then drives this hub
 * through `window.__POLE_UI_TEST_REALTIME__` as the server would.
 */
export interface UiTestRealtimeHub {
  connected: boolean
  /** The subscriptions currently held, as the console last requested them. */
  subscriptions: RealtimeSubscription[]
  change(change: Omit<RealtimeChange, 'version'>): void
  reconnecting(): void
  reconnected(): void
  close(): void
  revokeSession(): void
  revokeAccess(tenantId?: string): void
  revokeSubscription(subscription: RealtimeSubscription): void
}

declare global {
  interface Window {
    __POLE_UI_TEST_REALTIME__?: UiTestRealtimeHub
  }
}

export const realtimeEnabled = (): boolean => window.__POLE_UI_TEST__?.realtime === true

export function createRealtimeConnection(): RealtimeConnection {
  const listeners = {
    changed: [] as ((change: RealtimeChange) => void)[],
    sessionRevoked: [] as (() => void)[],
    accessRevoked: [] as ((tenantId?: string) => void)[],
    subscriptionRevoked: [] as ((subscription: RealtimeSubscription) => void)[],
    reconnecting: [] as (() => void)[],
    reconnected: [] as (() => void)[],
    close: [] as (() => void)[],
  }
  // The server keeps a subscription's identity across heartbeats; a new one would mean lost coverage.
  const coverage = (requests: RealtimeSubscription[]): RealtimeCoverage[] =>
    requests.map((request) => ({
      ...request,
      subscriptionId: [request.topic, request.tenantId, request.resourceId].join(':'),
      covered: true,
    }))
  const hub: UiTestRealtimeHub = {
    connected: false,
    subscriptions: [],
    change: (change) =>
      listeners.changed.forEach((listener) => listener({ version: 1, ...change })),
    reconnecting: () => listeners.reconnecting.forEach((listener) => listener()),
    reconnected: () => listeners.reconnected.forEach((listener) => listener()),
    close: () => {
      hub.connected = false
      listeners.close.forEach((listener) => listener())
    },
    revokeSession: () => listeners.sessionRevoked.forEach((listener) => listener()),
    revokeAccess: (tenantId) => listeners.accessRevoked.forEach((listener) => listener(tenantId)),
    revokeSubscription: (subscription) =>
      listeners.subscriptionRevoked.forEach((listener) => listener(subscription)),
  }
  window.__POLE_UI_TEST_REALTIME__ = hub
  return {
    start: async () => {
      hub.connected = true
    },
    stop: async () => {
      hub.connected = false
    },
    subscribe: async (requests) => {
      hub.subscriptions = requests
      return coverage(requests)
    },
    heartbeat: async () => coverage(hub.subscriptions),
    unsubscribe: async () => {
      hub.subscriptions = []
    },
    reportLifecycle: async () => true,
    onChanged: (callback) => listeners.changed.push(callback),
    onSessionRevoked: (callback) => listeners.sessionRevoked.push(callback),
    onAccessRevoked: (callback) => listeners.accessRevoked.push(callback),
    onSubscriptionRevoked: (callback) => listeners.subscriptionRevoked.push(callback),
    onReconnecting: (callback) => listeners.reconnecting.push(callback),
    onReconnected: (callback) => listeners.reconnected.push(callback),
    onClose: (callback) => listeners.close.push(callback),
  }
}
