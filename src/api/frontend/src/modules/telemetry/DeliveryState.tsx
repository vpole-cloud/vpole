// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useNow } from '../../hooks/useNow'
import { StatusBadge } from '../../ui/components'
import { relativeTime } from '../../ui/relativeTime'
import { isOld, stateNames, textsOf } from './texts'
import { clockTime } from './times'
import type { TelemetryDeliveryState, TelemetrySignalState } from './types'

/** What the state says, for the one hint of a page or list that shows it. */
export const deliveryMeaning =
  'Delivery says whether the destination accepts the data. It does not change the status of the services.'

const tones = {
  NotUsed: 'neutral',
  NoData: 'neutral',
  Delivering: 'success',
  Failing: 'danger',
} as const

/** The state of a destination or signal. An old state has no color, because it says nothing about now. */
export function StateBadge({
  state: { state },
  old = false,
}: {
  state: Pick<TelemetrySignalState, 'state'>
  old?: boolean
}) {
  return <StatusBadge tone={old ? 'neutral' : tones[state]}>{stateNames[state]}</StatusBadge>
}

/** The state of a whole destination, with its time when vPole has not read a newer one. */
export function DeliveryBadge({ delivery }: { delivery: TelemetryDeliveryState }) {
  const now = useNow()
  return isOld(delivery, now) ? (
    <StatusBadge>
      {stateNames[delivery.state]} at {clockTime(delivery.checkedAtUtc!, now)}
    </StatusBadge>
  ) : (
    <StateBadge state={delivery} />
  )
}

/** Why a delivery fails and since when, in a few words. */
export function FailureReason({
  state: { reason, sinceUtc },
  sendsHeaders,
}: {
  state: Pick<TelemetrySignalState, 'reason' | 'sinceUtc'>
  sendsHeaders: boolean
}) {
  const now = useNow()
  if (!reason) return null
  return (
    <small>
      {textsOf(reason, sendsHeaders).short}
      {/* "Unknown reason since 14:02" would say that the reason was known before. */}
      {sinceUtc && `${reason === 'Unknown' ? ',' : ''} since ${clockTime(sinceUtc, now)}`}
    </small>
  )
}

/** The state of a destination in a list. */
export function DeliveryCell({
  delivery,
  sendsHeaders,
}: {
  delivery: TelemetryDeliveryState
  sendsHeaders: boolean
}) {
  const now = useNow()
  return (
    <>
      <DeliveryBadge delivery={delivery} />
      {isOld(delivery, now) ? (
        <small>
          State is {relativeTime(Date.parse(delivery.checkedAtUtc!), now).replace('ago', 'old')}
        </small>
      ) : (
        <FailureReason state={delivery} sendsHeaders={sendsHeaders} />
      )}
    </>
  )
}
