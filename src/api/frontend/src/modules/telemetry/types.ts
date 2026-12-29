// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PaginatedResponse } from '../../types'
import type { GitOpsStatus } from '../../data/gitOps'

export interface TelemetrySignals {
  logs: boolean
  metrics: boolean
  traces: boolean
}
export type TelemetrySignal = keyof TelemetrySignals

export type TelemetryStateKind = 'NotUsed' | 'NoData' | 'Delivering' | 'Failing'

export type TelemetryReason =
  | 'CredentialsRejected'
  | 'NoAnswer'
  | 'CertificateNotTrusted'
  | 'AddressNotAllowed'
  | 'SecretNotReadable'
  | 'RateLimited'
  | 'DestinationError'
  | 'RequestRefused'
  | 'SettingsUnusable'
  | 'CollectorUnavailable'
  | 'Unknown'

export interface TelemetrySignalState {
  state: TelemetryStateKind
  reason: TelemetryReason | null
  sinceUtc: string | null
  lastAcceptedAtUtc: string | null
}

/** Whether data arrives. A signal that nobody sends there is null. */
export interface TelemetryDeliveryState extends Record<
  TelemetrySignal,
  TelemetrySignalState | null
> {
  state: TelemetryStateKind
  /** Null also when the reader may not see the destination. */
  reason: TelemetryReason | null
  sinceUtc: string | null
  /** When vPole last read the collector. When it is old, so is the state. */
  checkedAtUtc: string | null
}

export interface TelemetrySecretKey {
  secretId: string
  key: string
}

export interface TelemetryHeader {
  name: string
  value: TelemetrySecretKey
}

export type TelemetryTls =
  | { mode: 'SystemTrust' }
  | { mode: 'CustomCa'; certificate: TelemetrySecretKey }
  | { mode: 'Insecure' }

export type OtlpProtocol = 'Grpc' | 'HttpProtobuf'

export interface TelemetryDestinationSettings {
  kind: 'External'
  endpoint: string
  protocol: OtlpProtocol
  headers: TelemetryHeader[]
  tls: TelemetryTls
}

export interface TelemetryDestinationUsage {
  groupDefaults: number
  /** At most three of the groups that use the destination by default. */
  firstGroupIds: string[]
  resources: number
  /** Somebody uses it in a group that the reader may not see. The server does not say who or how many. */
  hiddenUsers: boolean
}

export interface TelemetryDestination {
  id: string
  name: string
  resourceGroupId: string
  isolationScopeId: string
  settings: TelemetryDestinationSettings
  revision: number
  createdAtUtc: string
  updatedAtUtc: string
  /** The answer to a write has neither the delivery nor the users. */
  delivery?: TelemetryDeliveryState | null
  usedBy?: TelemetryDestinationUsage | null
  gitOps?: GitOpsStatus | null
}

export interface NewTelemetryDestination {
  name: string
  resourceGroupId: string
  isolationScopeId: string
  settings: TelemetryDestinationSettings
}

export type TelemetryDestinationUser =
  | { kind: 'GroupDefault'; resourceGroupId: string; signals: TelemetrySignals }
  | {
      kind: 'Resource'
      resourceType: string
      resourceId: string
      name: string | null
      resourceGroupId: string
      signals: TelemetrySignals
    }

export interface TelemetryDestinationUsers {
  visible: PaginatedResponse<TelemetryDestinationUser>
  hiddenUsers: boolean
}

/** A destination as somebody sees it who may not see its group: then neither the ID nor the name. */
export type TelemetryReference =
  { visible: true; id: string; name: string } | { visible: false; id: null; name: null }

/** What a service chose for itself. */
export interface TelemetryBinding {
  id: string
  delivery:
    | { kind: 'Destination'; destination: TelemetryReference; signals: TelemetrySignals }
    | { kind: 'OptedOut' }
  revision: number
  createdAtUtc: string
  updatedAtUtc: string
  gitOps: GitOpsStatus | null
}

/** Data that did not arrive, because it came without the header of vPole. */
export interface TelemetryDrop {
  count: number
  sinceUtc: string
  lastAtUtc: string
}

export interface ResourceTelemetry {
  resourceType: string
  resourceId: string
  /** What a service of this type can send, whatever was chosen. */
  canSend: TelemetrySignals
  /** Null while the service follows its group. */
  binding: TelemetryBinding | null
  effective:
    | {
        kind: 'Delivered'
        destination: TelemetryReference
        signals: TelemetrySignals
        source: 'Resource' | 'ResourceGroup'
        delivery: TelemetryDeliveryState
      }
    | { kind: 'OptedOut' }
    | { kind: 'NotConfigured' }
  droppedWithoutHeader: Record<TelemetrySignal, TelemetryDrop | null> | null
}

export interface TelemetryGroupDefault {
  id: string
  resourceGroupId: string
  destination: TelemetryReference
  signals: TelemetrySignals
  /** The state of the destination for these signals, also when no service of the group sends one of them. */
  delivery: TelemetryDeliveryState
  revision: number
  createdAtUtc: string
  updatedAtUtc: string
}

export interface TelemetryGroupServicesPart {
  count: number
  /** The first ten by name. */
  first: { resourceType: string; resourceId: string; name: string }[]
}
/** The services of a group, by what a change of its default means to them. */
export interface TelemetryGroupServices {
  followDefault: TelemetryGroupServicesPart
  ownDestination: TelemetryGroupServicesPart
  optedOut: TelemetryGroupServicesPart
}

export interface TelemetryDestinationChoice {
  destinationId: string
  signals: TelemetrySignals
}
