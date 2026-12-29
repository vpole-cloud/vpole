// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  OtlpProtocol,
  TelemetryDestinationSettings,
  TelemetrySecretKey,
  TelemetryTls,
} from './types'

export interface HeaderRow extends TelemetrySecretKey {
  name: string
}

/** The settings of a destination as its forms hold them, complete or not. */
export interface Connection {
  endpoint: string
  protocol: OtlpProtocol
  headers: HeaderRow[]
  /** The secret with an own certificate authority; null trusts what the system trusts. */
  authority: TelemetrySecretKey | null
}
export type ConnectionProblems = Partial<Record<keyof Connection, string>>

export const protocolNames: Record<OtlpProtocol, string> = { HttpProtobuf: 'HTTP', Grpc: 'gRPC' }
export const noSecretKey: TelemetrySecretKey = { secretId: '', key: '' }
export const maximumHeaders = 16

export const connectionOf = ({
  endpoint,
  protocol,
  headers,
  tls,
}: TelemetryDestinationSettings): Connection => ({
  endpoint,
  protocol,
  headers: headers.map(({ name, value }) => ({ name, secretId: value.secretId, key: value.key })),
  authority:
    tls.mode === 'CustomCa'
      ? { secretId: tls.certificate.secretId, key: tls.certificate.key }
      : null,
})

/** An address that is not encrypted. */
export const isPlain = (endpoint: string) => /^http:/i.test(endpoint.trim())

/** What is sent: a plain address has no certificate, and no header, because its value would be readable. */
export const effective = (connection: Connection): Connection => ({
  ...connection,
  endpoint: connection.endpoint.trim(),
  ...(isPlain(connection.endpoint)
    ? { headers: [], authority: null }
    : { headers: connection.headers.map((row) => ({ ...row, name: row.name.trim() })) }),
})

export function settingsOf(connection: Connection): TelemetryDestinationSettings {
  const { endpoint, protocol, headers, authority } = effective(connection)
  const tls: TelemetryTls = isPlain(endpoint)
    ? { mode: 'Insecure' }
    : authority
      ? { mode: 'CustomCa', certificate: authority }
      : { mode: 'SystemTrust' }
  return {
    kind: 'External',
    endpoint,
    protocol,
    headers: headers.map(({ name, secretId, key }) => ({ name, value: { secretId, key } })),
    tls,
  }
}

const isComplete = ({ secretId, key }: TelemetrySecretKey) => Boolean(secretId && key)

function endpointProblem(endpoint: string, protocol: OtlpProtocol) {
  if (!endpoint) return 'Enter the address of the destination.'
  const url = URL.parse(endpoint)
  if (!url || !/^https?:\/\//i.test(endpoint))
    return 'Enter a whole address, for example https://otlp.example.net.'
  if (url.username || url.password)
    return 'Leave the user name and the password out. Send credentials in a header.'
  if (/[?#]/.test(endpoint)) return 'Leave out ? and # with what follows them.'
  if (protocol === 'Grpc' && url.pathname !== '/')
    return `A gRPC address has no path. Remove ${url.pathname} or choose HTTP.`
}

function headersProblem(headers: readonly HeaderRow[]) {
  if (headers.some((row) => !row.name || !isComplete(row)))
    return 'Give each header a name, a secret and a key.'
  if (headers.some((row) => !/^[\w!#$%&'*+.^`|~-]+$/.test(row.name)))
    return 'A header name cannot have spaces, colons or other special characters.'
  const names = headers.map((row) => row.name.toLowerCase())
  if (new Set(names).size !== names.length) return 'Each header can be there only once.'
}

/** What a form can tell before the server does. The server also knows the reserved header names. */
export function problemsOf(connection: Connection): ConnectionProblems {
  const { endpoint, protocol, headers, authority } = effective(connection)
  return {
    endpoint: endpointProblem(endpoint, protocol),
    headers: headersProblem(headers),
    authority: authority && !isComplete(authority) ? 'Select a secret and a key.' : undefined,
  }
}

/** Puts a new secret into the first header without one, or into a header of its own. */
export function withSecret(headers: readonly HeaderRow[], value: TelemetrySecretKey) {
  const empty = headers.findIndex((row) => !row.secretId)
  const index = empty < 0 ? headers.length : empty
  const rows = [...headers]
  rows[index] = { ...(rows[index] ?? newHeader(headers)), ...value }
  return { rows, index }
}
/** Nearly every provider asks for this one, so the first header starts with it. */
export const newHeader = (headers: readonly HeaderRow[]): HeaderRow => ({
  name: headers.length ? '' : 'Authorization',
  ...noSecretKey,
})
