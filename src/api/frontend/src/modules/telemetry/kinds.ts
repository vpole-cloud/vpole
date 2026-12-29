// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TelemetrySignal } from './types'

interface Kind {
  /** The type in a sentence. */
  name: string
  sources: Record<TelemetrySignal, string>
}

const traces = 'If the application sends them'
const database = (name: string, metrics: string): Kind => ({
  name,
  sources: { logs: `Output of ${name}`, metrics, traces: `${name} does not send traces` },
})

/** What a service of each type sends; see the table of sources in the README of the Telemetry feature. */
const kinds: Record<string, Kind> = {
  'pole/web-service': {
    name: 'This service',
    sources: { logs: 'Output of the containers', metrics: 'CPU and memory', traces },
  },
  'pole/postgresql': database(
    'PostgreSQL',
    'CPU, memory, connections, replication, storage and others',
  ),
  'pole/redis': database('Redis', 'CPU, memory, clients, keys and others'),
  'pole/seaweedfs': database('SeaweedFS', 'CPU, memory, requests, volumes and others'),
}
export const kindOf = (resourceType: string): Kind =>
  kinds[resourceType] ?? {
    name: 'This service',
    sources: { logs: 'Output of the containers', metrics: 'CPU and memory', traces },
  }

export const groupSources: Record<TelemetrySignal, string> = {
  logs: 'From every service',
  metrics:
    'CPU and memory of every service, metrics of databases, and of web services with a metrics port',
  traces: 'From web services and functions that send them',
}
