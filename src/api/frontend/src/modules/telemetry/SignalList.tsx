// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import './telemetry.css'
import { chosen } from './choice'
import { signalNames } from './texts'
import type { TelemetrySignals } from './types'

/** The chosen signals as small marks. */
export function SignalList({ signals }: { signals: TelemetrySignals }) {
  return (
    <ul className="telemetry-signals" aria-label="Signals">
      {chosen(signals).map((signal) => (
        <li key={signal}>{signalNames[signal]}</li>
      ))}
    </ul>
  )
}
