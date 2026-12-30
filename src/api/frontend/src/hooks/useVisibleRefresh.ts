// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useEffectEvent } from 'react'
import { useRealtimeInterest } from '../realtime/context'
import { usePageVisible } from '../realtime/usePageVisible'
import type { RealtimeSubscription } from '../realtime/types'

export function useVisibleRefresh(
  active: boolean,
  refresh: () => Promise<unknown>,
  milliseconds = 20000,
  realtime?: readonly RealtimeSubscription[],
) {
  const visible = usePageVisible()
  const covered = useRealtimeInterest(realtime, active && visible)
  const interval = covered ? 60000 : milliseconds
  // A page that renders more often than this interval must not start it again each time.
  const latest = useEffectEvent(() => void refresh())
  useEffect(() => {
    if (!active) return
    const reconnect = () => {
      if (!document.hidden) latest()
    }
    const timer = window.setInterval(reconnect, interval)
    document.addEventListener('visibilitychange', reconnect)
    window.addEventListener('online', reconnect)
    return () => {
      window.clearInterval(timer)
      document.removeEventListener('visibilitychange', reconnect)
      window.removeEventListener('online', reconnect)
    }
  }, [active, interval])
}
