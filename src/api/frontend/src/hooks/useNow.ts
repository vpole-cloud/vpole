// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'

/** The current time, read again every ten seconds, when the page becomes visible and when `version` changes. */
export function useNow(active = true, version?: number) {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    if (!active) return
    const updateClock = () => setNow(Date.now())
    updateClock()
    document.addEventListener('visibilitychange', updateClock)
    const timer = window.setInterval(updateClock, 10000)
    return () => {
      document.removeEventListener('visibilitychange', updateClock)
      window.clearInterval(timer)
    }
  }, [active, version])
  return now
}
