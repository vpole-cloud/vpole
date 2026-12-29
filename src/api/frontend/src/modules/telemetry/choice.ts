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

/** Every service sends logs and metrics. Only some types send traces, and the types of all services are not known here. */
const reachesAll = ({ signals }: Default) => signals.logs || signals.metrics

/** What a new default does to the services that follow it, and whether its text needs the types that send traces. */
function changeOf(count: number, before: Default | null, after: Default | null | undefined) {
  const one = count === 1
  const who = one ? '1 service' : `${count} services`
  const send = `${who} ${one ? 'sends' : 'send'}`
  const follow = `${who} ${one ? 'follows' : 'follow'} the`
  const says = (title: string, dependsOnTraces = false) => ({ title, dependsOnTraces })
  const signals = after ? listOf(chosen(after.signals)) : ''
  if (after === undefined || (after && !signals)) return says(`${follow} default`)
  if (!after) {
    if (!before) return says(`${send} nothing, as before`)
    return reachesAll(before)
      ? says(`${who} ${one ? 'stops' : 'stop'} sending data`)
      : says(`${who} ${one ? 'has' : 'have'} no default from now on`, true)
  }
  const sameDestination = before?.id === after.id
  if (sameDestination && signals === listOf(chosen(before.signals)))
    return says(`${follow} default`)
  if (!reachesAll(after) || (before && !reachesAll(before)))
    return says(`${follow} new default`, true)
  if (!before) return says(`${who} ${one ? 'starts' : 'start'} to send data`)
  return sameDestination
    ? says(`${send} ${signals} from now on`, after.signals.traces)
    : says(`${send} to ${after.destination} instead of ${before.destination}`)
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
  const change = changeOf(followDefault.count, before, after)
  return [
    followDefault.count
      ? { title: change.title, names: names(followDefault) }
      : { title: 'No service follows the default now', names: '' },
    followDefault.count > 0 &&
      change.dependsOnTraces && {
        title: 'Only web services and functions send traces',
        names: '',
      },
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
