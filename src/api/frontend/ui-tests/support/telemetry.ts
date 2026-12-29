// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  ResourceTelemetry,
  TelemetryBinding,
  TelemetryDeliveryState,
  TelemetryDestination,
  TelemetryDestinationUser,
  TelemetryGroupDefault,
  TelemetryReason,
  TelemetryReference,
  TelemetrySignal,
  TelemetrySignals,
  TelemetrySignalState,
} from '../../src/modules/telemetry/types'

const created = '2026-11-01T09:00:00Z'
const signals = ['logs', 'metrics', 'traces'] as const

export const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

export const delivering = (): TelemetrySignalState => ({
  state: 'Delivering',
  reason: null,
  sinceUtc: minutesAgo(26 * 60),
  lastAcceptedAtUtc: minutesAgo(0),
})
export const noData = (): TelemetrySignalState => ({
  state: 'NoData',
  reason: null,
  sinceUtc: null,
  lastAcceptedAtUtc: null,
})
export const failing = (reason: TelemetryReason, minutes = 25): TelemetrySignalState => ({
  state: 'Failing',
  reason,
  sinceUtc: minutesAgo(minutes),
  lastAcceptedAtUtc: minutesAgo(minutes + 1),
})

const order = ['NoData', 'Delivering', 'Failing']

/** The state of a destination as the server sums it up: the worst signal, and of equal ones the oldest. */
export const deliveryState = (
  used: Partial<Record<TelemetrySignal, TelemetrySignalState>>,
  checkedAtUtc = minutesAgo(0),
): TelemetryDeliveryState => {
  const [leading] = signals
    .flatMap((signal) => used[signal] ?? [])
    .sort(
      (one, other) =>
        order.indexOf(other.state) - order.indexOf(one.state) ||
        (one.sinceUtc ?? '').localeCompare(other.sinceUtc ?? ''),
    )
  return {
    state: leading?.state ?? 'NotUsed',
    reason: leading?.reason ?? null,
    sinceUtc: leading?.sinceUtc ?? null,
    checkedAtUtc,
    logs: used.logs ?? null,
    metrics: used.metrics ?? null,
    traces: used.traces ?? null,
  }
}

export const telemetryDestination = (
  id: string,
  changes: Partial<TelemetryDestination> = {},
): TelemetryDestination => ({
  id,
  name: id,
  resourceGroupId: 'group-apps',
  isolationScopeId: 'group-apps-default',
  settings: {
    kind: 'External',
    endpoint: 'https://otlp.example.net/otlp',
    protocol: 'HttpProtobuf',
    headers: [
      { name: 'Authorization', value: { secretId: 'secret-telemetry', key: 'authorization' } },
    ],
    tls: { mode: 'SystemTrust' },
  },
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  delivery: deliveryState({}),
  usedBy: { groupDefaults: 0, firstGroupIds: [], resources: 0, hiddenUsers: false },
  gitOps: null,
  ...changes,
})

export const defaultUser = (
  resourceGroupId: string,
  sent: TelemetrySignals = { logs: true, metrics: true, traces: true },
): TelemetryDestinationUser => ({ kind: 'GroupDefault', resourceGroupId, signals: sent })

export const serviceUser = (
  resourceType: string,
  service: { id: string; name: string; resourceGroupId: string },
  sent: TelemetrySignals = {
    logs: true,
    metrics: true,
    traces: resourceType === 'pole/web-service',
  },
): TelemetryDestinationUser => ({
  kind: 'Resource',
  resourceType,
  resourceId: service.id,
  name: service.name,
  resourceGroupId: service.resourceGroupId,
  signals: sent,
})

/** What a destination says about its users, for the same users as its list of them. */
export const usageOf = (users: readonly TelemetryDestinationUser[], hiddenUsers = false) => {
  const groups = users.filter((user) => user.kind === 'GroupDefault')
  return {
    groupDefaults: groups.length,
    firstGroupIds: groups.slice(0, 3).map((user) => user.resourceGroupId),
    resources: users.length - groups.length,
    hiddenUsers,
  }
}

export const hiddenDestination: TelemetryReference = { visible: false, id: null, name: null }
export const seen = ({ id, name }: { id: string; name: string }): TelemetryReference => ({
  visible: true,
  id,
  name,
})
/** What a service of a type can send. */
export const signalsOf = (resourceType: string): TelemetrySignals => ({
  logs: true,
  metrics: true,
  traces: resourceType === 'pole/web-service',
})

/** A service in a group without a default and without its own choice, unless `changes` say more. */
export const serviceTelemetry = (
  resourceType: string,
  resourceId: string,
  changes: Partial<ResourceTelemetry> = {},
): ResourceTelemetry => ({
  resourceType,
  resourceId,
  canSend: signalsOf(resourceType),
  binding: null,
  effective: { kind: 'NotConfigured' },
  droppedWithoutHeader: null,
  ...changes,
})
export const telemetryBinding = (
  delivery: TelemetryBinding['delivery'],
  changes: Partial<TelemetryBinding> = {},
): TelemetryBinding => ({
  id: 'choice-1',
  delivery,
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  gitOps: null,
  ...changes,
})
export const groupDefault = (
  resourceGroupId: string,
  destination: TelemetryReference,
  changes: Partial<TelemetryGroupDefault> = {},
): TelemetryGroupDefault => ({
  id: `default-of-${resourceGroupId}`,
  resourceGroupId,
  destination,
  signals: { logs: true, metrics: true, traces: true },
  delivery: deliveryState({ logs: delivering(), metrics: delivering(), traces: noData() }),
  revision: 1,
  createdAtUtc: created,
  updatedAtUtc: created,
  ...changes,
})
