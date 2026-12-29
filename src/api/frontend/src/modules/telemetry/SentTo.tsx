// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { chosen, hiddenDestination } from './choice'
import { DeliveryBadge } from './DeliveryState'
import { telemetryType } from './pages'
import { SignalList } from './SignalList'
import './telemetry.css'
import { isOld, reasonTexts } from './texts'
import { clockTime } from './times'
import type { TelemetryDeliveryState, TelemetryReference, TelemetrySignals } from './types'

/** The name of a destination as a link, or what stands for one that the reader may not see. */
export function DestinationName({ destination }: { destination: TelemetryReference }) {
  const { navigation } = useAppServices()
  return destination.visible ? (
    <a
      href={navigation.resourceHref({
        resourceTypeId: telemetryType,
        resourceId: destination.id,
      })}
    >
      {destination.name}
    </a>
  ) : (
    hiddenDestination
  )
}

/** What follows the name of the destination, with its punctuation. */
function detailOf(delivery: TelemetryDeliveryState, visible: boolean, now: number) {
  const { state, reason, sinceUtc } = delivery
  if (isOld(delivery, now)) return '. vPole cannot read the collector now.'
  if (state === 'NoData') return '. The first data can take a few minutes.'
  if (state !== 'Failing') return ''
  const since = sinceUtc ? ` since ${clockTime(sinceUtc, now)}` : ''
  if (!visible) return `${since && `,${since}`}. Ask somebody who can open it.`
  if (!reason) return since && `,${since}.`
  return `. ${reasonTexts[reason].title}${since}.${
    reason === 'CollectorUnavailable' ? ' Ask a platform administrator.' : ''
  }`
}

/** Where data goes, whether it arrives and which signals are sent. */
export function SentTo({
  destination,
  delivery,
  signals,
  origin,
}: {
  destination: TelemetryReference
  delivery: TelemetryDeliveryState
  /** Only what can be sent. */
  signals: TelemetrySignals
  /** Follows the name, such as the group that the choice comes from. */
  origin?: ReactNode
}) {
  const now = useNow()
  return (
    <div className="telemetry-state">
      <DeliveryBadge delivery={delivery} />
      <p>
        To <DestinationName destination={destination} />
        {origin}
        {detailOf(delivery, destination.visible, now)}
      </p>
      {chosen(signals).length > 0 && <SignalList signals={signals} />}
    </div>
  )
}
