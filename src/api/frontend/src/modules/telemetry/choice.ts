// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { signalNames } from './texts'
import type {
  TelemetryDestinationChoice,
  TelemetryGroupServices,
  TelemetryReference,
  TelemetrySignal,
  TelemetrySignals,
} from './types'

/** Where a service or a group sends its data. Only a service can follow its group. */
export type Target = 'group' | 'destination' | 'nowhere'

/** A choice as its form holds it, complete or not. */
export interface Choice {
  target: Target
  /** Empty when nothing is selected, and for a saved destination that the reader may not see. */
  destinationId: string
  signals: TelemetrySignals
}

export const everySignal: TelemetrySignals = { logs: true, metrics: true, traces: true }
export const noSignal: TelemetrySignals = { logs: false, metrics: false, traces: false }
const order = Object.keys(signalNames) as TelemetrySignal[]
const list = new Intl.ListFormat('en-GB')

export const chosen = (signals: TelemetrySignals) => order.filter((signal) => signals[signal])
export const both = (one: TelemetrySignals, other: TelemetrySignals): TelemetrySignals => ({
  logs: one.logs && other.logs,
  metrics: one.metrics && other.metrics,
  traces: one.traces && other.traces,
})
export const listOf = (signals: readonly TelemetrySignal[]) =>
  list.format(signals.map((signal) => signalNames[signal].toLowerCase()))

/** What a choice sends, for the summary beside the form: "logs and metrics, no traces". */
export function signalsText(signals: TelemetrySignals, canSend: TelemetrySignals) {
  const sent = chosen(both(signals, canSend))
  const left = chosen(canSend).filter((signal) => !sent.includes(signal))
  if (!sent.length) return 'None'
  const text = [listOf(sent), left.length && `no ${left.join(' and no ')}`]
    .filter(Boolean)
    .join(', ')
  return text[0].toUpperCase() + text.slice(1)
}

export const hiddenDestination = 'a destination in a group that you cannot see'
export const nameOf = (reference: TelemetryReference) => reference.name ?? hiddenDestination

export const deliveryOf = ({ destinationId, signals }: Choice): TelemetryDestinationChoice => ({
  destinationId,
  signals,
})

export interface ChoiceProblems {
  destination?: string
  signals?: string
}
/** What keeps a choice from being saved. `usable` are the destinations that the reader may choose. */
export function problemsOf(
  { target, destinationId, signals }: Choice,
  usable: readonly { id: string }[],
): ChoiceProblems {
  if (target !== 'destination') return {}
  return {
    destination: !destinationId
      ? 'Select a destination.'
      : usable.some(({ id }) => id === destinationId)
        ? undefined
        : 'Your access does not allow choosing this destination. Select another one.',
    signals: chosen(signals).length ? undefined : 'Select at least one.',
  }
}

const names = ({ count, first }: TelemetryGroupServices['followDefault']) =>
  [
    ...first.map(({ name }) => name),
    ...(count > first.length ? [`${count - first.length} more`] : []),
  ].join(', ')

export interface Default {
  /** The name for the reader. */
  destination: string
  /** Null for a hidden destination. The reader cannot choose another hidden one. */
  id: string | null
  signals: TelemetrySignals
}

/** What a new default does to the services that follow it. */
function changeOf(count: number, before: Default | null, after: Default | null | undefined) {
  const one = count === 1
  const who = one ? '1 service' : `${count} services`
  const send = `${who} ${one ? 'sends' : 'send'}`
  const follow = `${who} ${one ? 'follows' : 'follow'} the default`
  if (after === undefined) return follow
  if (!after)
    return before ? `${who} ${one ? 'stops' : 'stop'} sending data` : `${send} nothing, as before`
  if (!before) return `${who} ${one ? 'starts' : 'start'} to send data`
  if (before.id !== after.id)
    return `${send} to ${after.destination} instead of ${before.destination}`
  const signals = listOf(chosen(after.signals))
  if (!signals || signals === listOf(chosen(before.signals))) return follow
  return `${send} ${signals} from now on`
}

/**
 * What a new default of a group means to its services, a heading and the names for each part. Without
 * `after` the reader has not selected a destination yet.
 */
export function effectOnServices(
  { followDefault, ownDestination, optedOut }: TelemetryGroupServices,
  before: Default | null,
  after: Default | null | undefined,
) {
  const own = ownDestination.count
  const off = optedOut.count
  return [
    followDefault.count
      ? { title: changeOf(followDefault.count, before, after), names: names(followDefault) }
      : { title: 'No service follows the default now', names: '' },
    own > 0 && {
      title: own === 1 ? '1 keeps its own destination' : `${own} keep their own destination`,
      names: names(ownDestination),
    },
    off > 0 && {
      title: off === 1 ? '1 stays turned off' : `${off} stay turned off`,
      names: names(optedOut),
    },
  ].filter((part) => part !== false)
}
