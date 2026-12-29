// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type {
  TelemetryDeliveryState,
  TelemetryReason,
  TelemetrySignal,
  TelemetryStateKind,
} from './types'

export const signalNames: Record<TelemetrySignal, string> = {
  logs: 'Logs',
  metrics: 'Metrics',
  traces: 'Traces',
}

export const stateNames: Record<TelemetryStateKind, string> = {
  NotUsed: 'Not used',
  NoData: 'No data yet',
  Delivering: 'Delivering',
  Failing: 'Failing',
}

export interface ReasonTexts {
  /** The heading on the page of the destination. */
  title: string
  /** What the reader can do. */
  help: string
  /** After the state in a list or beside a signal. The time follows it. */
  short: string
  /** What the page offers, when the reader may do it. */
  action?: 'edit' | 'open-secret' | 'restore-access'
}

export const reasonTexts: Record<TelemetryReason, ReasonTexts> = {
  CredentialsRejected: {
    title: 'The destination rejects the credentials',
    help: 'Check the secrets of the headers. Data can be lost until this is fixed.',
    short: 'Credentials rejected',
    action: 'open-secret',
  },
  NoAnswer: {
    title: 'The destination does not answer',
    help: 'Check the address and the port.',
    short: 'No answer',
    action: 'edit',
  },
  CertificateNotTrusted: {
    title: 'The certificate is not trusted',
    help: 'Choose a certificate authority from a secret, or ask the provider for a valid certificate.',
    short: 'Certificate not trusted',
    action: 'edit',
  },
  AddressNotAllowed: {
    title: 'The address is not allowed',
    help: 'It leads to the internal network of the cluster. Ask a platform administrator to allow it.',
    short: 'Address not allowed',
    action: 'edit',
  },
  SecretNotReadable: {
    title: 'vPole can no longer read the secret',
    help: 'The access of this destination to its secret was removed.',
    short: 'Secret not readable',
    action: 'restore-access',
  },
  RateLimited: {
    title: 'The destination limits the rate',
    help: 'It refuses a part of the data, and this part is lost. Send fewer signals or raise the limit at the provider.',
    short: 'Limits the rate',
    action: 'edit',
  },
  DestinationError: {
    title: 'The destination has an error',
    help: 'It answers, but cannot take the data. vPole tries again. If this lasts, check the destination.',
    short: 'Has an error',
  },
  RequestRefused: {
    title: 'The destination refuses the data',
    help: 'Check the path of the endpoint, the protocol and the limits of the destination. Refused data is lost.',
    short: 'Refuses the data',
    action: 'edit',
  },
  SettingsUnusable: {
    title: 'The collector cannot use these settings',
    help: 'Check the header values and the certificate authority. Nothing is sent until this is fixed.',
    short: 'Settings cannot be used',
    action: 'edit',
  },
  CollectorUnavailable: {
    title: 'The telemetry collector is not available',
    help: 'The collector of this installation cannot take this destination now. Ask a platform administrator.',
    short: 'Collector not available',
  },
  Unknown: {
    title: 'The delivery fails',
    help: 'vPole does not know the reason. Check the destination, or ask a platform administrator.',
    short: 'Unknown reason',
  },
}

/** Rejected data without any header usually means that nobody has set the credentials yet. */
const missingCredentials: ReasonTexts = {
  title: 'The destination asks for credentials',
  help: 'This destination sends no header. Add the one that your provider asks for.',
  short: 'Credentials missing',
  action: 'edit',
}

export const textsOf = (reason: TelemetryReason, sendsHeaders: boolean) =>
  reason === 'CredentialsRejected' && !sendsHeaders ? missingCredentials : reasonTexts[reason]

/** What to do, with the names when one secret is concerned and the reader may see it. */
export function helpOf(
  reason: TelemetryReason,
  sendsHeaders: boolean,
  secret?: { name: string; key: string },
) {
  if (secret && sendsHeaders && reason === 'CredentialsRejected')
    return `Check the key ${secret.key} of the secret ${secret.name}. Data can be lost until this is fixed.`
  if (secret && reason === 'SecretNotReadable')
    return `The access of this destination to ${secret.name} was removed.`
  return textsOf(reason, sendsHeaders).help
}

const old = 10 * 60 * 1000

/**
 * When vPole has not read the collector for ten minutes, the state is only the last known one. A destination
 * that nobody uses has no state that could be old.
 */
export const isOld = (
  { state, checkedAtUtc }: Pick<TelemetryDeliveryState, 'state' | 'checkedAtUtc'>,
  now: number,
) => state !== 'NotUsed' && checkedAtUtc !== null && now - Date.parse(checkedAtUtc) > old
