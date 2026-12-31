// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api'
import { fieldRefusal } from '../../data/fieldRefusal'
import { quotaRefusal } from '../../data/quotaRefusal'
import type { SettingName, Settings } from './configurationDraft'

/** The names that the server gives the settings when it refuses one. */
const serverFields: Partial<Record<SettingName, string[]>> = {
  imageServer: ['spec.image.server'],
  imageName: ['spec.image.name'],
  imageTag: ['spec.image.tag'],
  instances: ['replicas'],
  computeProfileId: ['computeProfile', 'placement.computeProfile'],
  exposure: ['exposure'],
  listens: ['spec.config.portMappings'],
  targetPort: ['spec.config.portMappings.targetPort'],
  servicePort: ['spec.config.portMappings.servicePort'],
  portName: ['spec.config.portMappings.name'],
  command: ['spec.command'],
  args: ['spec.args'],
  userId: ['spec.userId'],
  startupKind: ['spec.probes.startup'],
  startupPath: ['spec.probes.startup.http.path'],
  startupPort: ['spec.probes.startup.http.port', 'spec.probes.startup.tcp.port'],
  startupCommand: ['spec.probes.startup.command'],
  livenessKind: ['spec.probes.liveness'],
  livenessPath: ['spec.probes.liveness.http.path'],
  livenessPort: ['spec.probes.liveness.http.port', 'spec.probes.liveness.tcp.port'],
  livenessCommand: ['spec.probes.liveness.command'],
  readinessKind: ['spec.probes.readiness'],
  readinessPath: ['spec.probes.readiness.http.path'],
  readinessPort: ['spec.probes.readiness.http.port', 'spec.probes.readiness.tcp.port'],
  readinessCommand: ['spec.probes.readiness.command'],
  metricsPort: ['spec.metrics.port'],
  metricsPath: ['spec.metrics.path'],
}
const quotas: Partial<Record<SettingName, string[]>> = {
  instances: ['WorkloadInstances'],
  computeProfileId: ['CpuMillis', 'MemoryMi'],
}

const addressesStay = (error: unknown) =>
  error instanceof ApiError && error.problem?.reasonCode === 'CustomHostnamesRequirePublicExposure'
    ? 'The service has addresses that somebody added. Remove them under Domains first.'
    : ''

/**
 * Why the server refused one of the settings that a field stands for, or nothing. The refusal is about the
 * values that were sent, so it goes away when the field changes. For `asked` see `quotaRefusal`.
 */
export const settingRefusal = (
  error: unknown,
  names: readonly SettingName[],
  sent: Settings | null,
  now: Settings,
  asked: 'new' | 'change' = 'new',
) =>
  names.some((name) => sent?.[name] !== now[name])
    ? ''
    : names
        .flatMap((name) => serverFields[name] ?? [])
        .map((field) => fieldRefusal(error, field))
        .find(Boolean) ||
      (names.includes('exposure') && addressesStay(error)) ||
      quotaRefusal(
        error,
        names.flatMap((name) => quotas[name] ?? []),
        asked,
      )

/** Whether the server refused a change because a connection needs a port that it removes or renames. */
export const isConnectedPortRefusal = (error: unknown) =>
  error instanceof ApiError &&
  error.code === 'web-services.connection-conflict' &&
  error.problem?.reasonCode === 'EndpointMissing'

/** Whether the server refused a change because of a variable from a connection or a Secret. */
export const isVariablesRefusal = (error: unknown) =>
  error instanceof ApiError &&
  error.code === 'web-services.dependency-unavailable' &&
  error.problem?.reasonCode !== 'CustomHostnamesRequirePublicExposure'
