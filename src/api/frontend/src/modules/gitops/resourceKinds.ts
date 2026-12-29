// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceTypeRegistration } from '../../shell/contracts'

interface Kind {
  /** The registered type whose label the console uses, or words for a kind without one. */
  label: { type: string } | string
  /** False when a resource that was made without Git has no manifest name, so Git cannot take it over. */
  adoptable?: false
}

/** Every kind of a manifest. The adoption form offers them in this order. */
const manifestKinds: Record<string, Kind> = {
  ResourceGroup: { label: 'Resource group' },
  IsolationScope: { label: 'Isolation scope' },
  WebService: { label: { type: 'pole/web-service' } },
  PostgresCluster: { label: { type: 'pole/postgresql' } },
  RedisService: { label: { type: 'pole/redis' } },
  SeaweedFSService: { label: { type: 'pole/seaweedfs' } },
  FunctionApp: { label: { type: 'pole/function-app' } },
  ResourceConnection: { label: 'Connection' },
  DomainZone: { label: 'Domain zone' },
  HostnameBinding: { label: 'Hostname' },
  Secret: { label: { type: 'pole/secret' } },
  SecretBinding: { label: 'Secret binding' },
  SourceRepository: { label: 'Source repository' },
  SourceBuildConfiguration: { label: 'Build configuration' },
  BackupDestination: { label: { type: 'pole/backup-destination' } },
  BackupPolicy: { label: { type: 'pole/backup-policy' } },
  TelemetryDestination: { label: 'Telemetry destination' },
  TelemetryBinding: { label: 'Telemetry binding', adoptable: false },
}

/** Resources that can block a plan although they have no manifest. */
const otherLabels: Record<string, string> = {
  BackupArchive: 'Backup history',
  TelemetryGroupDefault: 'Telemetry default of a group',
}

const find = <T>(values: Record<string, T>, kind: string): T | undefined =>
  Object.hasOwn(values, kind) ? values[kind] : undefined

export const declarableKinds: readonly string[] = Object.keys(manifestKinds)

export function canAdoptManual(kind: string) {
  const known = find(manifestKinds, kind)
  return known !== undefined && known.adoptable !== false
}

/** The registered type of a kind, for a link to a resource that the API names only by its kind. */
export function kindResourceType(kind: string): string | undefined {
  const label = find(manifestKinds, kind)?.label
  return typeof label === 'object' ? label.type : undefined
}

export function kindLabel(kind: string, resourceTypes: readonly ResourceTypeRegistration[]) {
  const label = find(manifestKinds, kind)?.label ?? find(otherLabels, kind) ?? kind
  return typeof label === 'string'
    ? label
    : (resourceTypes.find((type) => type.id === label.type)?.label ?? kind)
}
