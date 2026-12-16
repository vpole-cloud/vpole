// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr'
import type {
  RealtimeChange,
  RealtimeClientLifecycleReport,
  RealtimeCoverage,
  RealtimeSubscription,
} from './types'
import {
  boundedLifecycleCount,
  normalizeChange,
  normalizeCoverage,
  normalizeSubscription,
  type RealtimeWireChange,
  type RealtimeWireCoverage,
  type RealtimeWireSubscription,
} from './types'
export interface RealtimeConnection {
  start(): Promise<void>
  stop(): Promise<void>
  subscribe(requests: RealtimeSubscription[]): Promise<RealtimeCoverage[]>
  heartbeat(): Promise<RealtimeCoverage[]>
  unsubscribe(): Promise<void>
  reportLifecycle?(report: RealtimeClientLifecycleReport): Promise<boolean>
  onChanged(callback: (change: RealtimeChange) => void): void
  onSessionRevoked(callback: () => void): void
  onAccessRevoked(callback: (tenantId?: string) => void): void
  /** One subscription lost its resource or group; the tenant and other subscriptions stay. */
  onSubscriptionRevoked(callback: (subscription: RealtimeSubscription) => void): void
  onReconnecting(callback: () => void): void
  onReconnected(callback: () => void): void
  onClose(callback: () => void): void
}
export function createRealtimeConnection(baseUrl: string): RealtimeConnection {
  const hub = new HubConnectionBuilder()
    .withUrl(`${baseUrl}/api/v1/realtime/hub`, { withCredentials: true })
    .withAutomaticReconnect([0, 1000, 5000, 10000])
    .configureLogging(LogLevel.None)
    .build()
  return {
    start: () => hub.start(),
    stop: () => hub.stop(),
    subscribe: (requests) =>
      hub
        .invoke<RealtimeWireCoverage[]>('Subscribe', requests)
        .then((values) => values.map(normalizeCoverage)),
    heartbeat: () =>
      hub
        .invoke<RealtimeWireCoverage[]>('Heartbeat')
        .then((values) => values.map(normalizeCoverage)),
    unsubscribe: () => hub.invoke('Unsubscribe'),
    reportLifecycle: async (report) => {
      const counts = {
        reconnects: boundedLifecycleCount(report.reconnects),
        fallbacks: boundedLifecycleCount(report.fallbacks),
      }
      if (!counts.reconnects && !counts.fallbacks) return false
      try {
        return (await hub.invoke<unknown>('ReportClientLifecycle', counts)) === true
      } catch {
        return false
      }
    },
    onChanged: (callback) =>
      hub.on('Changed', (value: RealtimeWireChange) => callback(normalizeChange(value))),
    onSessionRevoked: (callback) => hub.on('SessionRevoked', callback),
    onAccessRevoked: (callback) =>
      hub.on('AccessRevoked', (tenantId: string | null) => callback(tenantId ?? undefined)),
    onSubscriptionRevoked: (callback) =>
      hub.on('SubscriptionRevoked', (value: RealtimeWireSubscription) =>
        callback(normalizeSubscription(value)),
      ),
    onReconnecting: (callback) => hub.onreconnecting(callback),
    onReconnected: (callback) => hub.onreconnected(callback),
    onClose: (callback) => hub.onclose(callback),
  }
}
